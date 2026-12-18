using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace WMS.Web.Controllers;

// MOCKUP (2026-12-17, waiting for Nut007's OK): scan app (PWA) screens on the new design, sample data only.
//   /M/Pack /M/Count   one screen per task (home, Locate, Put, Recv, Pick are real: MobileController), scanner-first (big scan box, hardware keys)
// Real build: one PWA shell, offline queue, scans post to the same services the desktop pages use.
[Authorize]
[Route("M")]
public sealed class MobileMockController : Controller
{
    [HttpGet("Pack")] public IActionResult Pack() => View("~/Views/M/Pack.cshtml");
    [HttpGet("Count")] public IActionResult Count() => View("~/Views/M/Count.cshtml");
}
