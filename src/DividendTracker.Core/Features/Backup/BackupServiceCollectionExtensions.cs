using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DividendTracker.Core.Features.Backup;

public static class BackupServiceCollectionExtensions
{
    public static IServiceCollection AddBackupFeature(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IBackupService, BackupService>();

        return services;
    }
}
