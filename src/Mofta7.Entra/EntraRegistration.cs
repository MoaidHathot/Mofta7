using Mofta7.Entra;

namespace Mofta7;

/// <summary>Fluent registration supplied by the optional Entra provider.</summary>
public static class EntraRegistration
{
    public static TBuilder AddEntra<TBuilder>(this IProviderBuilder<TBuilder> builder, TokenTarget target, EntraOptions options) =>
        builder.AddProvider(_ => new EntraProvider(target, options with
        {
            ProtectedCacheDirectory = options.ProtectedCacheDirectory ?? builder.ProtectedCacheDirectory
        }));
}
