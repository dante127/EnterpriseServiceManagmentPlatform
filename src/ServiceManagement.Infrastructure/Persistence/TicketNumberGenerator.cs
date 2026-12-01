using Microsoft.EntityFrameworkCore;
using ServiceManagement.Application.Common.Interfaces;

namespace ServiceManagement.Infrastructure.Persistence;

/// <summary>
/// Hands out ticket numbers from the database sequence created by the initial
/// migration. Using a sequence keeps numbering atomic under concurrency without
/// a locking counter table.
/// </summary>
public sealed class TicketNumberGenerator : ITicketNumberGenerator
{
    private readonly IApplicationDbContext _dbContext;

    public TicketNumberGenerator(IApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<string> NextAsync(CancellationToken cancellationToken = default)
    {
        // The row is fetched through the async enumerator directly. SqlQueryRaw returns a
        // *composable* query, so SingleAsync/FirstAsync wrap it in a derived table - and
        // SQL Server refuses NEXT VALUE FOR inside a derived table ("not allowed in ...
        // derived tables"). Every attempt to raise a ticket was failing with a 500 because
        // of this. Enumerating without a query operator keeps the statement top-level.
        var next = 0L;

        await foreach (var value in _dbContext.Database
            .SqlQueryRaw<long>("SELECT NEXT VALUE FOR dbo.TicketNumbers AS [Value]")
            .AsAsyncEnumerable()
            .WithCancellation(cancellationToken))
        {
            next = value;
            break;
        }

        return $"TKT-{next:D6}";
    }
}
