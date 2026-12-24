
using FarmAPI.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FarmAPI.Data.Configurations
{
    public class DeliveryBoyAreaAssignmentConfiguration
        : IEntityTypeConfiguration<DeliveryBoyAreaAssignment>
    {
        public void Configure(
            EntityTypeBuilder<DeliveryBoyAreaAssignment> builder)
        {
            builder.ToTable("delivery_boy_area_assignments");

            builder.HasKey(x => x.Id);

            builder.HasIndex(x => new { x.UserId, x.AreaId })
                .IsUnique();

            builder.HasOne(x => x.User)
                .WithMany(x => x.DeliveryBoyAreaAssignments)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            builder.HasOne(x => x.Area)
                .WithMany(x => x.DeliveryBoyAreaAssignments)
                .HasForeignKey(x => x.AreaId)
                .OnDelete(DeleteBehavior.Restrict);
        }
    }
}
