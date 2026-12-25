using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace IndustrialMonitoring.Api.Controllers;

/// <summary>
/// Base of every site-scoped controller. The route always names the site, the policy checks that the
/// user may access exactly that site, and derived controllers filter every query by <see cref="CurrentSite"/>.
/// Actions that change something add a stricter policy on top.
/// </summary>
[ApiController]
[Route("api/sites/{siteId}")]
[Produces("application/json")]
[Authorize(Policies.ViewSite)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public abstract class SiteControllerBase(SiteInventory inventory) : ControllerBase, IActionFilter
{
    protected Site CurrentSite { get; private set; } = null!;

    [NonAction]
    public void OnActionExecuting(ActionExecutingContext context)
    {
        // Reached only by users with access to all sites; others get 403 for a site they cannot see or that does not exist.
        if (inventory.Find(RouteData.Values["siteId"] as string) is { } site) CurrentSite = site;
        else context.Result = NotFound();
    }

    [NonAction]
    public void OnActionExecuted(ActionExecutedContext context) { }

    protected DeviceKey KeyOf(string deviceId) => new(CurrentSite.SiteId, deviceId);
}
