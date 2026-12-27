namespace Logistics.Infrastructure.Contracts;

/// <summary>
/// Thread-safe round-robin cursor for fair QueryDR recovery of expired pending deposit attempts.
/// </summary>
public sealed class DepositRecoveryCursor
{
    private readonly Lock _sync = new();
    private DateTimeOffset? _lastExpiresAt;
    private long _lastContractId;

    public (DateTimeOffset? LastExpiresAt, long LastContractId) Snapshot()
    {
        lock (_sync)
        {
            return (_lastExpiresAt, _lastContractId);
        }
    }

    public void Advance(DateTimeOffset expiresAt, long contractId)
    {
        lock (_sync)
        {
            _lastExpiresAt = expiresAt;
            _lastContractId = contractId;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _lastExpiresAt = null;
            _lastContractId = 0;
        }
    }
}
