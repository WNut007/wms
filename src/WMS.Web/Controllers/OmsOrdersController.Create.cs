using Microsoft.Extensions.Caching.Memory;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Web.Filters;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Create order — one form partial (_OrderForm) shown two ways:
//   GET  /Oms/Orders/Create        full page (deep link, "open full page")
//   GET  /Oms/Orders/CreatePanel   wide slide-over over the list (htmx)
//   POST /Oms/Orders/Create        JSON in, JSON out ({ ok, id, number, problems })
// Lookups used by the form, all scoped to the current Owner where it matters:
//   GET /Oms/Orders/Postal/{code}  sub-districts for a postal code
//   GET /Oms/Orders/Products?q=    Owner's products, multi-column search, then the Owner's pack / bundle SKUs
//   GET /Oms/Orders/Uoms/{id}      sell units of one Owner product
//   GET /Oms/Orders/Catalog        the Owner's whole catalogue (products + units + weights) for in-browser
//                                  search: cached 2 minutes per Owner, ETag so a reopened form gets a 304
public sealed partial class OmsOrdersController
{
    [HttpGet("Create")]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public async Task<IActionResult> Create(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("NoOwner");
        ViewData["OmsNav"] = "create";
        return View(owner);
    }

    [HttpGet("CreatePanel")]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public async Task<IActionResult> CreatePanel(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        return owner is null ? NotFound() : PartialView("_CreatePanel", owner);
    }

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.ORDERS", PermissionAction.Add)]
    public async Task<IActionResult> CreatePost([FromBody] OmsCreateOrderInput input, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();

        var result = await _orders.CreateManualAsync(_tenant.RequireTenantId(), input.ToRequest(owner.Id, DateTime.UtcNow), _user.UserId, ct);
        return Json(new
        {
            ok = result.Ok,
            id = result.OrderId,
            number = result.OrderNumber,
            problems = result.Problems.Select(p => new { field = p.Field, message = p.Message, warning = p.IsWarning, line = p.LineIndex }),
        });
    }

    [HttpGet("Postal/{code}")]
    public async Task<IActionResult> Postal(string code, CancellationToken ct)
    {
        if (code.Length != 5 || !code.All(char.IsDigit)) return Json(Array.Empty<object>());
        var matches = await _repos.Geo(_tenant.RequireTenantId()).FindByPostalCodeAsync(code, ct);
        return Json(matches.Select(m => new
        {
            id = m.SubDistrictId, sub = m.SubDistrictTh, subEn = m.SubDistrictEn,
            district = m.DistrictTh, province = m.ProvinceTh,
        }));
    }

    [HttpGet("Products")]
    public async Task<IActionResult> Products(string? q, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null || string.IsNullOrWhiteSpace(q)) return Json(Array.Empty<object>());
        var tenantId = _tenant.RequireTenantId();
        var hits = await _repos.Catalog(tenantId).SearchOwnerProductsAsync(owner.Id, q.Trim(), 20, ct);
        // Owner-defined pack / bundle SKUs (from the SKU mapping screen) after products.
        var skus = await _repos.SkuMappings(tenantId).SearchSellerSkusAsync(owner.Id, q.Trim(), 10, ct);
        return Json(hits.Select(h => new
        {
            id = h.ProductId, code = h.Code, name = h.Name, nameEn = h.NameEn, sku = h.OwnerSku, barcode = h.Barcode, brand = h.Brand,
            uomId = (Guid?)h.BaseUomId, uom = h.BaseUomCode, price = h.DefaultPrice, isSku = false,
        }).Concat(skus.Select(s => new
        {
            id = s.ItemId, code = s.SellerSku, name = s.ItemName, nameEn = (string?)null, sku = (string?)null, barcode = (string?)null, brand = (string?)null,
            uomId = (Guid?)null, uom = s.MappingType == "Bundle" ? "ชุด" : "แพ็ก", price = s.Price, isSku = true,
        })));
    }

    [HttpGet("Uoms/{productId:guid}")]
    public async Task<IActionResult> Uoms(Guid productId, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return Json(Array.Empty<object>());
        var uoms = await _repos.Catalog(_tenant.RequireTenantId()).GetProductUomsAsync(owner.Id, productId, ct);
        return Json(uoms.Select(u => new { id = u.UomId, code = u.Code, name = u.Name, factor = u.Factor, isBase = u.IsBase, price = u.Price, kg = u.WeightKg }));
    }

    // Above this many products the browser keeps using the server search.
    private const int CatalogLimit = 5000;

    [HttpGet("Catalog")]
    public async Task<IActionResult> Catalog(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NoContent();
        var tenantId = _tenant.RequireTenantId();
        var key = $"oms:catalog:{tenantId:N}:{owner.Id:N}";
        if (!_cache.TryGetValue(key, out (byte[] Body, string ETag) entry))
        {
            var cat = await _repos.Catalog(tenantId).GetOwnerCatalogAsync(owner.Id, CatalogLimit, ct);
            var uoms = cat.Uoms.ToLookup(u => u.ProductId);
            // Short keys: a few thousand products stay a few hundred KB before gzip.
            var body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                complete = cat.Complete,
                items = cat.Products.Select(p => new
                {
                    id = p.ProductId, c = p.Code, n = p.Name, e = p.NameEn, s = p.OwnerSku, b = p.Barcode, f = p.RecentOrders,
                    u = uoms[p.ProductId].Select(u => new { id = u.UomId, c = u.Code, x = u.Factor, p = u.Price, kg = u.WeightKg, b = u.IsBase }),
                }),
            });
            var etag = "\"" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body))[..20] + "\"";
            // Kept gzipped (JSON shrinks ~8x); nothing secret in it, so compression is safe here.
            using var ms = new MemoryStream();
            using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest))
                gz.Write(body);
            entry = (ms.ToArray(), etag);
            _cache.Set(key, entry, TimeSpan.FromMinutes(2));
        }

        Response.Headers.CacheControl = "private, no-cache";
        Response.Headers.ETag = entry.ETag;
        Response.Headers.Vary = "Accept-Encoding";
        if (Request.Headers.IfNoneMatch.ToString() == entry.ETag) return StatusCode(304);
        if (Request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            Response.Headers.ContentEncoding = "gzip";
            return File(entry.Body, "application/json");
        }
        using var unzip = new System.IO.Compression.GZipStream(new MemoryStream(entry.Body), System.IO.Compression.CompressionMode.Decompress);
        using var plain = new MemoryStream();
        await unzip.CopyToAsync(plain, ct);
        return File(plain.ToArray(), "application/json");
    }
}
