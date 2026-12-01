using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ServiceManagement.Domain.Tickets;

namespace ServiceManagement.Infrastructure.Persistence.Configurations.Tickets;

public sealed class TicketConfiguration : IEntityTypeConfiguration<Ticket>
{
    public void Configure(EntityTypeBuilder<Ticket> builder)
    {
        builder.ToTable("Tickets");

        builder.HasKey(ticket => ticket.Id);

        builder.Property(ticket => ticket.TicketNumber)
            .HasMaxLength(32)
            .IsRequired();

        builder.HasIndex(ticket => ticket.TicketNumber)
            .IsUnique();

        builder.Property(ticket => ticket.Title)
            .HasMaxLength(300)
            .IsRequired();

        builder.HasIndex(ticket => ticket.Title);

        // Description is free text: nvarchar(max) keeps long incidents supported.
        builder.Property(ticket => ticket.Description)
            .HasMaxLength(8000)
            .IsRequired();

        // Rowversion drives optimistic concurrency: conflicting saves surface as
        // DbUpdateConcurrencyException and are reported as HTTP 409.
        builder.Property(ticket => ticket.RowVersion)
            .IsRowVersion();

        // A repeated create with the same idempotency key must not duplicate a ticket.
        builder.HasIndex(ticket => ticket.IdempotencyKey)
            .IsUnique()
            .HasFilter("[IdempotencyKey] IS NOT NULL");

        // Every ticket query carries a global `!IsDeleted` filter, so the soft-delete
        // column belongs at the front of the composite indexes rather than needing an
        // index of its own. `[IsDeleted] = 0` is the hot partition: the SLA monitor, the
        // dashboard and ticket search all read live rows only, and deleted rows are the
        // minority that never need to be scanned.
        //
        // The bare (Status)/(SlaStatus)/(ReportedAt) indexes these replace were each
        // missing the filter, so SQL Server had to seek the index and then join back to
        // the table to reject deleted rows - the cost this avoids.
        builder.HasIndex(ticket => new { ticket.IsDeleted, ticket.ReportedAt })
            .HasDatabaseName("IX_Tickets_Live_ReportedAt")
            .HasFilter("[IsDeleted] = 0");

        builder.HasIndex(ticket => new { ticket.IsDeleted, ticket.Status })
            .HasDatabaseName("IX_Tickets_Live_Status")
            .HasFilter("[IsDeleted] = 0");

        // One index serves both the SLA filter in ticket search and the SLA monitor's own
        // predicate (live, not completed, ordered by due date). A second index on the same
        // columns with a narrower filter would be redundant: SQL Server can use this one
        // for both, and duplicate indexes only cost write throughput.
        builder.HasIndex(ticket => new { ticket.IsDeleted, ticket.SlaStatus, ticket.ResolutionDueAt })
            .HasDatabaseName("IX_Tickets_Live_Sla")
            .HasFilter("[IsDeleted] = 0");

        // Scope and assignment filters - the columns the requester-scoped query and the
        // team queue filter on.
        builder.HasIndex(ticket => new { ticket.IsDeleted, ticket.RequesterId })
            .HasDatabaseName("IX_Tickets_Live_Requester")
            .HasFilter("[IsDeleted] = 0");

        builder.HasIndex(ticket => new { ticket.IsDeleted, ticket.AssignedToId })
            .HasDatabaseName("IX_Tickets_Live_AssignedTo")
            .HasFilter("[IsDeleted] = 0");

        builder.HasIndex(ticket => new { ticket.IsDeleted, ticket.AssignedTeamId })
            .HasDatabaseName("IX_Tickets_Live_AssignedTeam")
            .HasFilter("[IsDeleted] = 0");

        // The three columns above are also foreign keys, and EF Core requires an index
        // leading on the FK column - the composites cannot serve that role because their
        // leading column is IsDeleted. Declared explicitly rather than left to convention so
        // the intent is visible and the migration does not try to drop them.
        builder.HasIndex(ticket => ticket.RequesterId);
        builder.HasIndex(ticket => ticket.AssignedToId);
        builder.HasIndex(ticket => ticket.AssignedTeamId);

        // Dimension filters that are cheap and low-cardinality: keep them plain.
        builder.HasIndex(ticket => ticket.PriorityId);
        builder.HasIndex(ticket => ticket.ServiceId);
        builder.HasIndex(ticket => ticket.CategoryId);

        builder.HasOne(ticket => ticket.Service)
            .WithMany(service => service.Tickets)
            .HasForeignKey(ticket => ticket.ServiceId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(ticket => ticket.Category)
            .WithMany()
            .HasForeignKey(ticket => ticket.CategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(ticket => ticket.Priority)
            .WithMany()
            .HasForeignKey(ticket => ticket.PriorityId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(ticket => ticket.Requester)
            .WithMany()
            .HasForeignKey(ticket => ticket.RequesterId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(ticket => ticket.AssignedTo)
            .WithMany()
            .HasForeignKey(ticket => ticket.AssignedToId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(ticket => ticket.AssignedTeam)
            .WithMany()
            .HasForeignKey(ticket => ticket.AssignedTeamId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasMany(ticket => ticket.Comments)
            .WithOne(comment => comment.Ticket)
            .HasForeignKey(comment => comment.TicketId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(ticket => ticket.AssignmentHistory)
            .WithOne(history => history.Ticket)
            .HasForeignKey(history => history.TicketId)
            .OnDelete(DeleteBehavior.Cascade);

        // Soft-deleted tickets are invisible to every query.
        builder.HasQueryFilter(ticket => !ticket.IsDeleted);

        builder.Navigation(ticket => ticket.Comments)
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Navigation(ticket => ticket.AssignmentHistory)
            .UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}
