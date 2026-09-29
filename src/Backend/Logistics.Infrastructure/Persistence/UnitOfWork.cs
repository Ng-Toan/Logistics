using Logistics.Application.Abstractions.Persistence;
using Microsoft.EntityFrameworkCore.Storage;

namespace Logistics.Infrastructure.Persistence;

internal sealed class UnitOfWork : IUnitOfWork
{
    private readonly LogisticsDbContext _dbContext;

    private IDbContextTransaction? _currentTransaction;

    public UnitOfWork(LogisticsDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task<int> SaveChangesAsync(
        CancellationToken cancellationToken = default)
    {
        return _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task BeginTransactionAsync(
        CancellationToken cancellationToken = default)
    {
        if (_currentTransaction is not null)
        {
            throw new InvalidOperationException(
                "A database transaction is already active.");
        }

        _currentTransaction =
            await _dbContext.Database.BeginTransactionAsync(
                cancellationToken);
    }

    public async Task CommitTransactionAsync(
        CancellationToken cancellationToken = default)
    {
        if (_currentTransaction is null)
        {
            throw new InvalidOperationException(
                "There is no active database transaction to commit.");
        }

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            await _currentTransaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await _currentTransaction.RollbackAsync(
                CancellationToken.None);

            throw;
        }
        finally
        {
            await DisposeCurrentTransactionAsync();
        }
    }

    public async Task RollbackTransactionAsync(
        CancellationToken cancellationToken = default)
    {
        if (_currentTransaction is null)
        {
            return;
        }

        try
        {
            await _currentTransaction.RollbackAsync(cancellationToken);
        }
        finally
        {
            _dbContext.ChangeTracker.Clear();
            await DisposeCurrentTransactionAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeCurrentTransactionAsync();
    }

    private async ValueTask DisposeCurrentTransactionAsync()
    {
        if (_currentTransaction is null)
        {
            return;
        }

        await _currentTransaction.DisposeAsync();
        _currentTransaction = null;
    }
}