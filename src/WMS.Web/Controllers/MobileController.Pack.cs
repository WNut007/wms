using Microsoft.AspNetCore.Mvc;

namespace WMS.Web.Controllers;

// Scan app: pack. The handheld lists orders waiting at pack and then drives the SAME scan-to-pack service as the
// desk station (/PackStation/State|Scan|OpenCarton|ChangeBox|CloseCarton|Adjust|CloseOrder), so cartons, serial
// checks, box rules, weight rules, the scan log and the outbox events are identical. Only the queue lives here:
//   GET /M/Pack  page        GET /M/Api/Pack?q=  orders waiting (pending pack task, or picked SO not opened yet)
public sealed partial class MobileController
{
    [HttpGet("Pack")] public IActionResult Pack() => View("~/Views/M/Pack.cshtml");

    [HttpGet("Api/Pack")]
    public Task<IActionResult> PackQueue(string? q, CancellationToken ct) => Run(async () =>
        new { rows = await Repo.PackQueueAsync(Wh, _user.UserId, string.IsNullOrWhiteSpace(q) ? null : q.Trim(), ct) });
}
