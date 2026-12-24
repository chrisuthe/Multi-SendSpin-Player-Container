using Sendspin.SDK.Connection.Noise;

namespace MultiRoomAudio.Services;

internal static class PlayerIdentity
{
    internal static string DirectoryFor(string configPath, Guid id) =>
        Path.Combine(configPath, "sendspin", id.ToString("N"));

    internal static (SendspinIdentity Identity, FilePairingRecordStore Pairings) Open(string configPath, Guid id)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Cannot persist the Sendspin identity. Check players.yaml permissions and restart.");

        var path = DirectoryFor(configPath, id);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var store = new FileSendspinIdentityStore(Path.Combine(path, "identity.bin"));
        return (SendspinIdentity.FromStore(store), new FilePairingRecordStore(Path.Combine(path, "pairings.json")));
    }

    internal static void Delete(string configPath, Guid id)
    {
        if (id == Guid.Empty)
            return;

        var path = DirectoryFor(configPath, id);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
