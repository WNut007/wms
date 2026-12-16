using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using WMS.Api.Data;
using WMS.Api.Endpoints;
using WMS.Api.Infrastructure;
using WMS.Common.Auditing;
using WMS.Common.Multitenancy;
using WMS.Contracts.V1;
using WMS.DAL.Multitenancy;
using WMS.DAL.Repositories.Master.Skus;
using WMS.Integration.Auth;
using WMS.Integration.Data;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;
builder.Services.Configure<ApiOptions>(cfg.GetSection(ApiOptions.Section));
var apiOpt = cfg.GetSection(ApiOptions.Section).Get<ApiOptions>() ?? new ApiOptions();
if (apiOpt.Environment is not ("live" or "test")) throw new InvalidOperationException("Api:Environment must be live or test");

var master = cfg.GetConnectionString("MasterDb");
var template = cfg.GetConnectionString("TenantTemplate");
if (string.IsNullOrWhiteSpace(master) || string.IsNullOrWhiteSpace(template))
    throw new InvalidOperationException("ConnectionStrings:MasterDb and ConnectionStrings:TenantTemplate are required.");

builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IAuditContextProvider, ApiAuditContextProvider>();
builder.Services.AddSingleton<IMasterConnectionFactory>(_ => new MasterConnectionFactory(master));
builder.Services.AddSingleton<ITenantModuleReader, TenantModuleReader>();

// Control plane (clients, owners list, call log) is always the live tenant DB.
// Business data is the live DB, or {db}_Sandbox on sandbox-api (ADR-022 §8).
var dataTemplate = apiOpt.IsSandbox ? template.Replace("{0}", "{0}" + apiOpt.SandboxDatabaseSuffix) : template;
builder.Services.AddSingleton<ITenantConnectionFactory>(sp => new TenantConnectionFactory(master, dataTemplate,
    sp.GetRequiredService<IMemoryCache>(), sp.GetRequiredService<IAuditContextProvider>()));
builder.Services.AddSingleton<IApiClientRepositoryFactory>(sp => new ApiClientRepositoryFactory(
    new TenantConnectionFactory(master, template, new MemoryCache(new MemoryCacheOptions()))));

builder.Services.AddSingleton<IApiKeyStore, ApiKeyStore>();
builder.Services.AddSingleton<ApiKeyResolver>();
builder.Services.AddSingleton<IApiKeyResolver>(sp => sp.GetRequiredService<ApiKeyResolver>());
builder.Services.AddSingleton<IApiKeyCache>(sp => sp.GetRequiredService<ApiKeyResolver>());
builder.Services.AddSingleton<ClientRateLimiter>();
builder.Services.AddSingleton<ISkuRepositoryFactory, SkuRepositoryFactory>();
builder.Services.AddSingleton<ApiReadRepository>();
builder.Services.AddSingleton<ProductUpsertService>();

builder.Services.Configure<JsonOptions>(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    var host = apiOpt.IsSandbox ? "https://sandbox-api.shipcodehub.com" : "https://api.shipcodehub.com";
    o.SwaggerDoc("wms-v1", new OpenApiInfo
    {
        Title = "Ship Code WMS API",
        Version = "v1",
        Description = $"{host}/wms/v1 · ส่ง key ใน header Authorization: Bearer sk_live_... (sandbox ใช้ sk_test_...)." +
                      " ข้อผิดพลาดเป็น application/problem+json มี code และ requestId",
    });
    o.AddServer(new OpenApiServer { Url = host });
    o.AddSecurityDefinition("apiKey", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "sk_<env>_<keyId>_<secret>",
        Description = "API key จากหน้า ผู้เชื่อมต่อ & API key ใน WMS",
    });
    o.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "apiKey" } }] = Array.Empty<string>(),
    });
    foreach (var xml in new[] { "WMS.Api.xml", "WMS.Contracts.xml" })
    {
        var path = Path.Combine(AppContext.BaseDirectory, xml);
        if (File.Exists(path)) o.IncludeXmlComments(path);
    }
});

var app = builder.Build();

// Malformed JSON body -> problem+json instead of an empty 400.
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (BadHttpRequestException ex) when (!ctx.Response.HasStarted)
    {
        await Problem.Write(ctx, 400, ErrorCodes.InvalidJson, "อ่าน JSON ไม่ได้: " + (ex.InnerException?.Message ?? ex.Message));
    }
});

app.MapGet("/healthz", () => Results.Text("Healthy")).ExcludeFromDescription();
app.MapGet("/", () => Results.Redirect("/docs")).ExcludeFromDescription();
app.UseSwagger(o => o.RouteTemplate = "docs/{documentName}/openapi.json");
app.UseSwaggerUI(o =>
{
    o.RoutePrefix = "docs";
    o.DocumentTitle = "Ship Code API docs";
    o.SwaggerEndpoint("/docs/wms-v1/openapi.json", "WMS v1");
});

app.UseWhen(c => c.Request.Path.StartsWithSegments("/wms/v1"), b => b.UseMiddleware<ApiGateMiddleware>());
app.MapWmsV1();
app.MapFallback((HttpContext ctx) => Problem.Of(ctx, 404, ErrorCodes.NotFound, "ไม่พบ endpoint นี้ ดูรายการที่ /docs"));

app.Run();

public partial class Program;
