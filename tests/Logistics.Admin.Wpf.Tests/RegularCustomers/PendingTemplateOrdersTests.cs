using System.IO;
using Logistics.Admin.Wpf.Services;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Tests.RegularCustomers;

public sealed class PendingTemplateOrdersTests
{
    [Fact]
    public void Reopening_store_replays_original_payload_and_only_matching_command_can_remove_it()
    {
        var directory = Path.Combine(Path.GetTempPath(), "log40-pending-" + Guid.NewGuid().ToString("N"));
        var address = new Uri("http://localhost:5084/");
        var command = new CreateTransportRequestFromTemplateRequest
        {
            CustomerId = 12,
            TemplateId = 34,
            CommandId = Guid.NewGuid(),
            Note = "Ghi chú gốc",
            UseFrameworkAgreement = true,
            RequestedDeliveryAt = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.FromHours(7))
        };
        var entry = new PendingTemplateOrders.Entry(DateTimeOffset.UtcNow, command);

        try
        {
            new PendingTemplateOrders(directory, address).Save(1, 12, 34, entry);
            var reopened = new PendingTemplateOrders(directory, address);
            Assert.Throws<IOException>(() => reopened.Save(1, 12, 34, entry));
            reopened.Remove(1, 12, 34, Guid.NewGuid());
            var retry = Assert.IsType<PendingTemplateOrders.Entry>(reopened.Read(1, 12, 34));
            Assert.Equal(entry.SavedAt, retry.SavedAt);
            Assert.Equal(command.CommandId, retry.Command.CommandId);
            Assert.Equal(command.Note, retry.Command.Note);
            Assert.Equal(command.UseFrameworkAgreement, retry.Command.UseFrameworkAgreement);
            Assert.Equal(command.RequestedDeliveryAt, retry.Command.RequestedDeliveryAt);
            Assert.Null(reopened.Read(2, 12, 34));
            Assert.Null(new PendingTemplateOrders(directory, new Uri("http://localhost:5085/")).Read(1, 12, 34));
            reopened.Remove(1, 12, 34, command.CommandId);
            Assert.Null(reopened.Read(1, 12, 34));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory)) File.Delete(file);
                Directory.Delete(directory);
            }
        }
    }
}
