using Fatorgi.Api.Data;

namespace Fatorgi.Api.Common;

/// <summary>Who may call an endpoint. The app only hides buttons; these are what refuse.</summary>
public enum Need
{
    /// <summary>Signed in, even if banned or expired (to learn the account's status).</summary>
    SignedIn,

    /// <summary>Signed in and not banned, deleted or expired.</summary>
    Active,

    /// <summary>An active member of a shop.</summary>
    Member,

    /// <summary>The shop's owner or one of its admins.</summary>
    Manager,

    /// <summary>The shop's owner.</summary>
    Owner,

    /// <summary>The provider.</summary>
    PlatformAdmin,
}

public static class AccessExtensions
{
    public static TBuilder Requires<TBuilder>(this TBuilder builder, Need need)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.RequireAuthorization();
        builder.AddEndpointFilter(async (context, next) =>
        {
            var accessor = context.HttpContext.RequestServices.GetRequiredService<CallerAccessor>();
            var caller = await accessor.GetAsync(context.HttpContext.RequestAborted);
            if (caller is null) return ApiError.Unauthorized();
            if (need == Need.SignedIn) return await next(context);
            if (!caller.IsActive)
            {
                return caller.Status == AccountStatus.Deleted ? ApiError.Unauthorized() : ApiError.Forbidden(caller.Status);
            }

            var allowed = need switch
            {
                Need.Active => true,
                Need.Member => caller.Membership is not null,
                Need.Manager => caller.Membership is { } m && ShopRoles.CanManage(m.Role),
                Need.Owner => caller.Membership is { Role: ShopRoles.Owner },
                Need.PlatformAdmin => caller.IsPlatformAdmin,
                _ => false,
            };
            return allowed ? await next(context) : ApiError.Forbidden();
        });
        return builder;
    }

    public static async Task<Caller> CallerAsync(this HttpContext http) =>
        await http.RequestServices.GetRequiredService<CallerAccessor>().GetAsync(http.RequestAborted)
        ?? throw new InvalidOperationException("Endpoint is missing Requires(...).");
}
