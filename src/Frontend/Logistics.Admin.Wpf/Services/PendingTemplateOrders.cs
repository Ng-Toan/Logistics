using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Logistics.Contracts.TransportRequests;

namespace Logistics.Admin.Wpf.Services;

internal sealed class PendingTemplateOrders(string directory, Uri apiAddress)
{
    internal sealed record Entry(DateTimeOffset SavedAt, CreateTransportRequestFromTemplateRequest Command);

    private string PathFor(long account, long customer, long template)
    {
        var key = FormattableString.Invariant($"{apiAddress.AbsoluteUri}\n{account}\n{customer}\n{template}");
        return Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }

    public Entry? Read(long account, long customer, long template)
    {
        using var file = TryOpen(PathFor(account, customer, template));
        if (file is null) return null;
        var entry = JsonSerializer.Deserialize<Entry>(file);
        if (entry?.Command is not { CommandId: { } id } || id == Guid.Empty ||
            entry.Command.CustomerId != customer || entry.Command.TemplateId != template)
            throw new IOException("Lệnh tạo đơn đã lưu không hợp lệ.");
        return entry;
    }

    private static FileStream? TryOpen(string path)
    {
        try { return File.OpenRead(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Save(long account, long customer, long template, Entry entry)
    {
        Directory.CreateDirectory(directory);
        var destination = PathFor(account, customer, template);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, entry);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: false);
        }
        finally { File.Delete(temporary); }
    }

    public void Remove(long account, long customer, long template, Guid? commandId)
    {
        var path = PathFor(account, customer, template);
        // Serialize removals so an older window cannot remove a newer command.
        using var mutex = new Mutex(false, "Local\\LogisticsTemplateOrder-" + Path.GetFileNameWithoutExtension(path));
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try
        {
            if (Read(account, customer, template)?.Command.CommandId == commandId)
                File.Delete(path);
        }
        finally { mutex.ReleaseMutex(); }
    }
}
