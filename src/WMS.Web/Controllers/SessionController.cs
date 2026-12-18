using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace WMS.Web.Controllers;

// Scanner pages keep scans in an outbox while signed out; after signing in again (another tab) they need a fresh
// anti-forgery token for the new identity before sending the rest.
[Authorize]
[Route("Session")]
public sealed class SessionController : Controller
{
    private readonly IAntiforgery _af;
    public SessionController(IAntiforgery af) => _af = af;

    [HttpGet("Csrf")]
    public IActionResult Csrf() => Json(new { token = _af.GetAndStoreTokens(HttpContext).RequestToken });
}
