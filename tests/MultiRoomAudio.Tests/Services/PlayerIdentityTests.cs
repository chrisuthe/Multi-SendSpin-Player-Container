using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using MultiRoomAudio.Services;
using Sendspin.SDK.Connection.Noise;
using Xunit;

namespace MultiRoomAudio.Tests.Services;

public sealed class PlayerIdentityTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();

    [Fact]
    public void MissingStorageId_CannotCreateASharedIdentity()
    {
        Assert.Throws<ArgumentException>(() => PlayerIdentity.Open(_root.FullName, Guid.Empty));
        Assert.Empty(_root.GetFileSystemInfos());
    }

    [Fact]
    public void LegacyPlayers_KeepSeparateCredentialsAcrossRenameAndRestart_UntilDeleted()
    {
        var env = TriggerTestHarness.CreateEnvironment(_root.FullName);
        File.WriteAllText(env.PlayersConfigPath, "Office: {}\nKitchen: {}\n");
        ConfigurationService Load() => new(NullLogger<ConfigurationService>.Instance, env);
        var config = Load();
        var id = config.GetPlayer("Office")!.IdentityId;
        var otherId = config.GetPlayer("Kitchen")!.IdentityId;
        var (office, records) = PlayerIdentity.Open(env.ConfigPath, id);
        var (kitchen, otherRecords) = PlayerIdentity.Open(env.ConfigPath, otherId);
        Assert.NotEqual(office.PeerId, kitchen.PeerId);
        var record = new PairingRecord(RandomNumberGenerator.GetBytes(32), PskCategory.LongTerm, kitchen.PeerId);
        records.Upsert(record);
        Assert.Empty(otherRecords.List());

        if (!OperatingSystem.IsWindows())
        {
            foreach (var file in Directory.GetFiles(Path.Combine(env.ConfigPath, "sendspin"), "*", SearchOption.AllDirectories))
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        config = Load();
        Assert.Equal(id, config.GetPlayer("Office")!.IdentityId);
        Assert.True(config.RenamePlayer("Office", "Study"));
        config.UpdatePlayerField("Study", p =>
        {
            p.Device = "other";
            p.AdvertisedFormat = "pcm-48000-16";
        }, save: false);
        Assert.True(config.Save());
        config = Load();
        var (study, restored) = PlayerIdentity.Open(env.ConfigPath, config.GetPlayer("Study")!.IdentityId);
        Assert.Equal(office.PeerId, study.PeerId);
        Assert.Equal(record.PskId, Assert.Single(restored.List()).PskId);
        Assert.True(config.DeletePlayer("Study"));
        Assert.False(Directory.Exists(Path.Combine(env.ConfigPath, "sendspin", id.ToString("N"))));
        Assert.Equal(kitchen.PeerId, PlayerIdentity.Open(env.ConfigPath, otherId).Identity.PeerId);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
