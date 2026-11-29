using Microsoft.EntityFrameworkCore;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Identity;

namespace SMGS.Infrastructure.Data;

internal static class VoucherConfiguration
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<VoucherOffer>(e =>
        {
            e.ToTable("voucher_offers");
            e.Property(v => v.Name).HasMaxLength(120);
            e.HasOne<Museum>().WithMany().HasForeignKey(v => v.MuseumId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RedeemedVoucher>(e =>
        {
            e.ToTable("redeemed_vouchers");
            e.Property(v => v.Name).HasMaxLength(120);
            e.Property(v => v.DiscountAmount).HasPrecision(18, 2);
            e.HasIndex(v => new { v.UserId, v.RequestId }).IsUnique();
            e.HasIndex(v => v.OrderId).IsUnique();
            e.HasOne<ApplicationUser>().WithMany().HasForeignKey(v => v.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<VoucherOffer>().WithMany().HasForeignKey(v => v.OfferId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<PurchaseOrder>().WithMany().HasForeignKey(v => v.OrderId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
