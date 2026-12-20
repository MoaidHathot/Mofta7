using Mofta7.OAuth;

namespace Mofta7;

/// <summary>Fluent registration supplied by the optional OAuth provider.</summary>
public static class OAuthRegistration
{
    public static TBuilder AddClientCredentials<TBuilder>(this IProviderBuilder<TBuilder> builder, TokenTarget target,
        Uri tokenEndpoint, string clientId, Func<CancellationToken, ValueTask<string>> secret, string application) =>
        builder.AddProvider(s => new ClientCredentialsProvider(target, tokenEndpoint, clientId, secret, application,
            s.GetService(typeof(TimeProvider)) as TimeProvider));
}
