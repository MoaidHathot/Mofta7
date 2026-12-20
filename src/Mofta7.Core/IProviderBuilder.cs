namespace Mofta7;

/// <summary>Minimal registration contract for provider extensions. The provider package only needs Core,
/// even when the host uses a dependency injection container. Read defaults at provider creation time.</summary>
public interface IProviderBuilder<out TBuilder>
{
    string? ProtectedCacheDirectory { get; }
    TBuilder AddProvider(Func<IServiceProvider, IAuthenticationProvider> provider);
}
