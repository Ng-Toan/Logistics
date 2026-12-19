using Logistics.Contracts.Settings;

namespace Logistics.Application.Settings;

public interface ISystemSettingsReader
{
    Task<SystemSettingsData> ReadAsync(CancellationToken ct = default);
}
