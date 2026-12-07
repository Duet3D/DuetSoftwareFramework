using Microsoft.Extensions.DependencyInjection;

namespace DuetControlServer.LedStrips;

/// <summary>
/// Extensions for the service collection
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Add LED strip functionality to the service collection
    /// </summary>
    /// <param name="services">Service collection</param>
    /// <returns>Service collection</returns>
    public static IServiceCollection AddLedStrips(this IServiceCollection services)
        => services.AddSingleton<LedStripManager>();
}
