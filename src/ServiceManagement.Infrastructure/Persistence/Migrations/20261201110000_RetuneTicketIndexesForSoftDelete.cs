using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServiceManagement.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Replaces the flat single-column ticket indexes with composite indexes that lead on
    /// the soft-delete column.
    ///
    /// Every ticket query carries a global <c>!IsDeleted</c> filter, so the previous
    /// <c>(Status)</c>, <c>(SlaStatus)</c> and <c>(ReportedAt)</c> indexes made SQL Server
    /// seek the index and then look the row up to reject deleted ones. Leading with
    /// <c>IsDeleted</c> and filtering to the live partition keeps the seek and the filter
    /// in the same structure.
    ///
    /// The removed indexes are dropped explicitly rather than left in place: an index that
    /// no query can use is pure write cost, and the ticket table is the busiest one here.
    /// </summary>
    public partial class RetuneTicketIndexesForSoftDelete : Migration
    {
        private static readonly string[] ReplacedIndexes =
        [
            "IX_Tickets_Status",
            "IX_Tickets_SlaStatus",
            "IX_Tickets_ReportedAt",
            "IX_Tickets_ResolutionDueAt",
            "IX_Tickets_RequesterId",
            "IX_Tickets_AssignedToId",
            "IX_Tickets_AssignedTeamId"
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var index in ReplacedIndexes)
            {
                migrationBuilder.DropIndex(name: index, table: "Tickets");
            }

            migrationBuilder.CreateIndex(
                name: "IX_Tickets_Live_ReportedAt",
                table: "Tickets",
                columns: new[] { "IsDeleted", "ReportedAt" },
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Tickets_Live_Status",
                table: "Tickets",
                columns: new[] { "IsDeleted", "Status" },
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Tickets_Live_Sla",
                table: "Tickets",
                columns: new[] { "IsDeleted", "SlaStatus", "ResolutionDueAt" },
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Tickets_Live_Requester",
                table: "Tickets",
                columns: new[] { "IsDeleted", "RequesterId" },
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Tickets_Live_AssignedTo",
                table: "Tickets",
                columns: new[] { "IsDeleted", "AssignedToId" },
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Tickets_Live_AssignedTeam",
                table: "Tickets",
                columns: new[] { "IsDeleted", "AssignedTeamId" },
                filter: "[IsDeleted] = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var index in new[]
                     {
                         "IX_Tickets_Live_ReportedAt",
                         "IX_Tickets_Live_Status",
                         "IX_Tickets_Live_Sla",
                         "IX_Tickets_Live_Requester",
                         "IX_Tickets_Live_AssignedTo",
                         "IX_Tickets_Live_AssignedTeam"
                     })
            {
                migrationBuilder.DropIndex(name: index, table: "Tickets");
            }

            migrationBuilder.CreateIndex(name: "IX_Tickets_Status", table: "Tickets", column: "Status");
            migrationBuilder.CreateIndex(name: "IX_Tickets_SlaStatus", table: "Tickets", column: "SlaStatus");
            migrationBuilder.CreateIndex(name: "IX_Tickets_ReportedAt", table: "Tickets", column: "ReportedAt");
            migrationBuilder.CreateIndex(name: "IX_Tickets_ResolutionDueAt", table: "Tickets", column: "ResolutionDueAt");
            migrationBuilder.CreateIndex(name: "IX_Tickets_RequesterId", table: "Tickets", column: "RequesterId");
            migrationBuilder.CreateIndex(name: "IX_Tickets_AssignedToId", table: "Tickets", column: "AssignedToId");
            migrationBuilder.CreateIndex(name: "IX_Tickets_AssignedTeamId", table: "Tickets", column: "AssignedTeamId");
        }
    }
}
