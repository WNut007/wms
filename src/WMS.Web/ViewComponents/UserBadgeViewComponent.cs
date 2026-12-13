using Microsoft.AspNetCore.Mvc;
using WMS.Common.Multitenancy;
using WMS.Web.Services.Auth;

namespace WMS.Web.ViewComponents;

// Users → Detail card: employee code, badge code and PIN for the badge + PIN login.
public sealed class UserBadgeViewComponent : ViewComponent
{
    private readonly BadgeLoginService _badge;
    private readonly ITenantContext _tenant;

    public UserBadgeViewComponent(BadgeLoginService badge, ITenantContext tenant)
    {
        _badge = badge;
        _tenant = tenant;
    }

    public async Task<IViewComponentResult> InvokeAsync(Guid userId)
    {
        var info = await _badge.GetInfoAsync(_tenant.RequireTenantId(), userId, HttpContext.RequestAborted);
        return View(new UserBadgeCardModel(userId, info));
    }
}

public sealed record UserBadgeCardModel(Guid UserId, WMS.DAL.Repositories.Security.UserBadgeInfo? Info);
