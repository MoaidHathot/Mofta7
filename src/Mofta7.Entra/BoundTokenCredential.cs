using Azure.Core;

namespace Mofta7.Entra;

/// <summary>Azure SDK bridge for a preselected account and exact scopes. Restrict the consuming client's endpoint to the same target.</summary>
public sealed class BoundTokenCredential(IBearerSource source) : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        GetTokenAsync(requestContext, cancellationToken).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        if (requestContext.Claims != null || requestContext.TenantId != null || requestContext.IsCaeEnabled ||
            requestContext.IsProofOfPossessionEnabled ||
            !source.Target.Scopes.ToHashSet(StringComparer.Ordinal).SetEquals(requestContext.Scopes))
            throw new Mofta7Exception(AuthError.TargetMismatch);
        var token = await source.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        return new AccessToken(token.Reveal(), token.ExpiresOn);
    }
}
