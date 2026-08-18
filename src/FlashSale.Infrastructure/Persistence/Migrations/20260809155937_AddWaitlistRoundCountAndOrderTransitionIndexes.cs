using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlashSale.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWaitlistRoundCountAndOrderTransitionIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_order_transitions_order_id",
                table: "order_transitions");

            migrationBuilder.CreateIndex(
                name: "IX_waitlist_campaign_id_round_count",
                table: "waitlist",
                columns: new[] { "campaign_id", "round_count" },
                filter: "status = 'Waiting'");

            migrationBuilder.CreateIndex(
                name: "IX_order_transitions_order_id_created_at",
                table: "order_transitions",
                columns: new[] { "order_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_waitlist_campaign_id_round_count",
                table: "waitlist");

            migrationBuilder.DropIndex(
                name: "IX_order_transitions_order_id_created_at",
                table: "order_transitions");

            migrationBuilder.CreateIndex(
                name: "IX_order_transitions_order_id",
                table: "order_transitions",
                column: "order_id");
        }
    }
}
