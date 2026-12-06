using Acre.Data;
using Acre.Infrastructure;
using Acre.Pages.Admin;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Acre.Tests;

public sealed class WorkerStatusTests
{
    [Fact]
    public void A_database_failure_names_its_SQL_state_and_constraint_but_no_values()
    {
        var unique = new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", "23505",
            detail: "Key (\"Key\")=(changes:1:owner:someone@example.test) already exists.", tableName: "Outbox", constraintName: "IX_Outbox_Key");
        var error = AcreWorker.Describe(new DbUpdateException("An error occurred while saving the entity changes.", unique));
        Assert.Equal("DbUpdateException 23505 IX_Outbox_Key", error);
        Assert.DoesNotContain("example.test", error);
        Assert.Equal("InvalidOperationException", AcreWorker.Describe(new InvalidOperationException("x")));
    }

    [Fact]
    public void A_source_shows_a_running_or_queued_sync_instead_of_its_last_result()
    {
        var then = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
        var later = then.AddHours(1);
        IntegrationSummary Source(DateTimeOffset? attempt, DateTimeOffset? success, DateTimeOffset? queued, string? error, bool running) =>
            new(1, "tenant", DirectoryKind.Entra, true, then, attempt, success, queued, error, running);

        Assert.Equal("source.status.running", Source(later, then, null, null, true).Status);
        Assert.Equal("source.status.running", Source(later, then, null, "coverage", true).Status);
        Assert.Equal("source.status.queued", Source(then, then, later, null, false).Status);
        Assert.Equal("source.status.connected", Source(then, then, null, null, false).Status);
        Assert.Equal("source.status.coverage", Source(then, then, null, "coverage", false).Status);
        Assert.Equal("source.status.failed", Source(later, then, null, "failed", false).Status);
        Assert.Equal("source.status.awaiting", Source(null, null, null, null, false).Status);
    }
}
