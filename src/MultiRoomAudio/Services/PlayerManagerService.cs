using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using MultiRoomAudio.Audio;
using MultiRoomAudio.Audio.PulseAudio;
using MultiRoomAudio.Exceptions;
using MultiRoomAudio.Hubs;
using MultiRoomAudio.Models;
using MultiRoomAudio.Utilities;
using Sendspin.SDK.Audio;
using Sendspin.SDK.Client;
using Sendspin.SDK.Connection;
using Sendspin.SDK.Discovery;
using Sendspin.SDK.Models;
using Sendspin.SDK.Synchronization;
using static MultiRoomAudio.Utilities.BackgroundTaskExecutor;
// Alias to disambiguate from MultiRoomAudio.Models.PlayerState (lifecycle enum)
using SdkPlayerState = Sendspin.SDK.Models.PlayerState;

namespace MultiRoomAudio.Services;

/// <summary>
/// Manages the lifecycle of all Sendspin players.
/// Handles creation, connection, state management, and disposal.
/// Integrates with ConfigurationService for persistence and autostart.
/// </summary>
public class PlayerManagerService : IAsyncDisposable, IDisposable
{
    private readonly ILogger<PlayerManagerService> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ConfigurationService _config;
    private readonly EnvironmentService _environment;
    private readonly IHubContext<PlayerStatusHub> _hubContext;

    /// <summary>
    /// Raised whenever player status changes (same moments as the SignalR broadcast).
    /// The MQTT bridge subscribes to mirror state without polling.
    /// </summary>
    public event Action? PlayersChanged;

    private readonly VolumeCommandRunner _volumeRunner;
    private readonly BackendFactory _backendFactory;
    private readonly TriggerService _triggerService;
    private readonly IServiceProvider _serviceProvider;
    private readonly VersionService _versionService;
    private readonly ConcurrentDictionary<string, PlayerContext> _players = new();
    private readonly MdnsServerDiscovery _serverDiscovery;
    private bool _disposed;
    private readonly object _playersLock = new();

    /// <summary>
    /// Tracks players pending reconnection with their retry state.
    /// </summary>
    private readonly ConcurrentDictionary<string, ReconnectionState> _pendingReconnections = new();

    /// <summary>
    /// Cancellation token source for the reconnection background task.
    /// </summary>
    private CancellationTokenSource? _reconnectionCts;

    /// <summary>
    /// Background task that processes pending reconnections.
    /// </summary>
    private Task? _reconnectionTask;

    /// <summary>
    /// Whether continuous mDNS discovery is running to detect server reappearance.
    /// </summary>
    private bool _mdnsWatchActive;

    /// <summary>
    /// Signal to wake the reconnection loop immediately (e.g. when mDNS discovers a server).
    /// </summary>
    private readonly SemaphoreSlim _reconnectionSignal = new(0, 1);

    /// <summary>
    /// Cached server URI from mDNS discovery to avoid race conditions.
    /// </summary>
    private Uri? _cachedServerUri;

    /// <summary>
    /// Expiry time for the cached server URI.
    /// </summary>
    private DateTime _cachedServerUriExpiry = DateTime.MinValue;

    /// <summary>
    /// Lock for serializing mDNS discovery requests.
    /// </summary>
    private readonly SemaphoreSlim _discoveryLock = new(1, 1);

    /// <summary>
    /// PulseAudio subscription service for device change events (may be null on non-PA systems).
    /// </summary>
    private readonly PulseAudioSubscriptionService? _subscriptionService;

    /// <summary>
    /// Tracks players waiting for their audio device to reappear (USB reconnect).
    /// Key: player name, Value: device identifiers for matching.
    /// </summary>
    private readonly ConcurrentDictionary<string, DevicePendingState> _devicePendingPlayers = new();

    /// <summary>
    /// Tracks players with pending device loss (waiting for grace period before deciding to disconnect).
    /// Used to handle USB bus glitches where sink temporarily disappears but device stays plugged in.
    /// </summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _deviceLossGracePeriods = new();

    /// <summary>
    /// Grace period before reacting to device loss errors.
    /// USB bus glitches are very brief - the sink typically reappears within a second.
    /// </summary>
    private const int DeviceLossGracePeriodMs = 1500;

    /// <summary>
    /// Lock to serialize sink event processing. Prevents concurrent device loss/reappear checks
    /// that can cause race conditions when PulseAudio fires multiple events rapidly.
    /// </summary>
    private readonly SemaphoreSlim _sinkEventLock = new(1, 1);

    /// <summary>
    /// State for a player waiting for device reconnection.
    /// </summary>
    private record DevicePendingState(
        PlayerConfiguration Config,
        DeviceConfiguration? DeviceConfig,
        DateTime LostAt,
        bool WasPlaying
    );

    #region Constants

    /// <summary>
    /// Local circular buffer capacity for decompressed PCM audio (in milliseconds).
    ///
    /// This is the TimedAudioBuffer size - how much decoded audio we can hold locally.
    /// Initialized from EnvironmentService.BufferSeconds (default 30 seconds). Provides
    /// uninterrupted playback during network hiccups and lightweight reconnects. At 48kHz
    /// stereo float32, 30s is approximately 11MB per player.
    ///
    /// Note: This is DIFFERENT from the advertised buffer_capacity, which controls how far
    /// ahead the server sends compressed audio and is derived by the SDK (see below).
    /// </summary>
    private readonly int _localBufferCapacityMs;

    /// <summary>
    /// Target buffer level for playback readiness (in milliseconds).
    ///
    /// Playback starts when the local buffer reaches 80% of this value (200ms).
    /// Lower values = faster playback start but more sensitive to jitter.
    ///
    /// This is NOT a buffer capacity - it's a threshold for when to START playing.
    /// The actual buffer can hold much more (see _localBufferCapacityMs).
    ///
    /// With SDK's HasMinimalSync (2 clock measurements), typical startup is 300-500ms.
    /// </summary>
    private const int PlaybackStartThresholdMs = 250;

    /// <summary>
    /// Sync correction options for the SDK's corrector (<c>ITimedAudioBuffer.Read</c>).
    /// </summary>
    /// <remarks>
    /// Deadband, speed cap and the one-shot snap threshold are left at the SDK defaults, which
    /// carry the spec's limits (+/-0.5% speed cap, 100us deadband, 5ms snap). Only the values we
    /// deliberately differ on are set here. MaxSpeedCorrection and ResamplingThresholdMicroseconds
    /// are deliberately unset: both are inert on this path - the buffer self-applies correction as
    /// frame stepping rather than driving a resampler, and a value above the spec cap is clamped.
    /// </remarks>
    internal static readonly SyncCorrectionOptions PulseAudioSyncOptions = new()
    {
        // Re-anchor at 500ms (same as default)
        ReanchorThresholdMicroseconds = 500_000,

        // Standard startup grace period
        StartupGracePeriodMicroseconds = 500_000,

        // Grace window for scheduled start time - allows playback to begin when
        // within this threshold of the scheduled time. Without a grace window,
        // micro-jitter in timing can cause the "scheduled start not reached"
        // issue where playback never starts because it's always "just barely"
        // in the future.
        ScheduledStartGraceWindowMicroseconds = 10_000,  // 10ms (SDK default)
    };

    /// <summary>
    /// Timeout for mDNS server discovery.
    /// </summary>
    private static readonly TimeSpan MdnsDiscoveryTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long to cache a discovered server URI before re-discovering.
    /// </summary>
    private static readonly TimeSpan CachedServerTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Timeout for graceful disposal of player resources.
    /// </summary>
    private static readonly TimeSpan DisposalTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Maximum allowed length for player names.
    /// </summary>
    private const int MaxPlayerNameLength = 100;

    /// <summary>
    /// Pattern for valid player names.
    /// Allows any printable characters except control characters (supports international characters).
    /// </summary>
    private static readonly Regex ValidPlayerNamePattern = new(
        @"^[^\x00-\x1F\x7F]+$",
        RegexOptions.Compiled);

    /// <summary>
    /// Initial delay before first reconnection attempt.
    /// </summary>
    private static readonly TimeSpan InitialReconnectDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Maximum delay between reconnection attempts (caps exponential backoff).
    /// </summary>
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Maximum number of reconnection attempts before giving up (0 = unlimited).
    /// </summary>
    private const int MaxReconnectAttempts = 0; // Unlimited - keep trying forever

    /// <summary>
    /// Maximum time to attempt lightweight reconnect before falling back to full teardown.
    /// During lightweight reconnect, the pipeline/buffer/player stay alive so audio
    /// continues playing from the 30s buffer while the WebSocket reconnects.
    /// </summary>
    private static readonly TimeSpan LightweightReconnectTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Grace period after connection during which volume updates from MA are ignored.
    /// This allows the startup volume to "win" the initial sync battle with Music Assistant.
    /// </summary>
    private static readonly TimeSpan VolumeGracePeriod = TimeSpan.FromSeconds(5);

    #endregion

    #region Helper Methods

    /// <summary>
    /// Determines if a player is in an active state where it can receive commands.
    /// Active states include Starting, Connecting, Connected, Playing, and Buffering.
    /// </summary>
    /// <param name="state">The player state to check.</param>
    /// <returns>True if the player is in an active state.</returns>
    private static bool IsPlayerInActiveState(Models.PlayerState state)
    {
        return state == Models.PlayerState.Starting ||
               state == Models.PlayerState.Connecting ||
               state == Models.PlayerState.Connected ||
               state == Models.PlayerState.Playing ||
               state == Models.PlayerState.Buffering;
    }

    /// <summary>
    /// Disposes all resources for a player context in the correct order.
    /// Used by RemoveAndDisposePlayerAsync, Dispose, and DisposeAsync.
    /// Ensures all resources are disposed even if some throw exceptions.
    /// </summary>
    private static async Task DisposePlayerContextAsync(PlayerContext context)
    {
        List<Exception>? exceptions = null;

        // Dispose each resource, collecting any exceptions
        // Continue disposing remaining resources even if one fails
        try
        {
            await context.Client.DisposeAsync();
        }
        catch (Exception ex)
        {
            exceptions ??= new List<Exception>();
            exceptions.Add(ex);
        }

        try
        {
            await context.Pipeline.DisposeAsync();
        }
        catch (Exception ex)
        {
            exceptions ??= new List<Exception>();
            exceptions.Add(ex);
        }

        try
        {
            await context.Player.DisposeAsync();
        }
        catch (Exception ex)
        {
            exceptions ??= new List<Exception>();
            exceptions.Add(ex);
        }

        // Dispose the CancellationTokenSource to release internal resources
        try
        {
            context.Cts.Dispose();
        }
        catch (Exception ex)
        {
            exceptions ??= new List<Exception>();
            exceptions.Add(ex);
        }

        // If any exceptions occurred, throw an AggregateException
        if (exceptions != null)
        {
            throw new AggregateException("One or more errors occurred during player context disposal", exceptions);
        }
    }

    /// <summary>
    /// Pushes the current configured volume to the server.
    /// Called on connection and when playback starts to ensure server has correct volume.
    /// This addresses the issue where the SDK sends volume:100 in the initial hello,
    /// overriding the user's configured volume.
    /// </summary>
    private async Task PushVolumeToServerAsync(string name, PlayerContext context)
    {
        if (!IsPlayerInActiveState(context.State))
        {
            _logger.LogDebug("Skipping volume push for '{Name}' - not in active state ({State})",
                name, context.State);
            return;
        }

        try
        {
            // Prevent feedback loop with PlayerStateChanged handler
            context.IsUpdatingFromServer = true;
            _logger.LogInformation("VOLUME [PushToServer] Player '{Name}': {Volume}%",
                name, context.Config.Volume);
            await context.Client.SetVolumeAsync(context.Config.Volume);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to push volume to server for player '{Name}'", name);
        }
        finally
        {
            context.IsUpdatingFromServer = false;
        }
    }

    /// <summary>
    /// Hardware volume percentage used for all audio outputs.
    /// Set to 80% to avoid clipping while allowing server to control actual volume.
    /// </summary>
    private const int HardwareVolumePercent = 80;

    #endregion

    /// <summary>
    /// Internal context holding all objects for a player instance.
    /// </summary>
    private record PlayerContext(
        ISendspinClient Client,
        Guid IdentityId,
        IAudioPipeline Pipeline,
        IAudioPlayer Player,
        IClockSynchronizer ClockSync,
        ClientCapabilities Capabilities,
        PlayerConfig Config,
        DateTime CreatedAt,
        CancellationTokenSource Cts,
        DeviceCapabilities? DeviceCapabilities = null
    )
    {
        public Models.PlayerState State { get; set; } = Models.PlayerState.Created;
        public AudioDevice? CachedDevice { get; set; }
        public string? ErrorMessage { get; set; }
        public bool IncompatibleServer { get; set; }
        public DateTime? ConnectedAt { get; set; }
        public DateTime? DisconnectedAt { get; set; }  // For lightweight reconnect window tracking
        public int InitialVolume { get; init; } // Store initial volume to detect resets
        public long SamplesPlayed { get; set; }
        public bool? LastConfirmedMuted { get; set; } // Track last mute state echoed to server
        public DateTime? LastMuteChangeAt { get; set; } // Track when we last changed mute (for grace period)

        // Server info captured during connection/handshake
        public string? ServerName { get; set; }       // Friendly name from MA handshake (server/hello)
        public string? ConnectedAddress { get; set; } // IP:port we connected to

        // Event handler references for proper cleanup (prevents memory leaks)
        public EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateHandler { get; set; }
        public EventHandler<AudioPipelineState>? PipelineStateHandler { get; set; }
        public EventHandler<AudioPipelineError>? PipelineErrorHandler { get; set; }
        public EventHandler<AudioPlayerError>? PlayerErrorHandler { get; set; }
        public EventHandler<GroupState>? GroupStateHandler { get; set; }
        // SDK 5.4.0: Handler for individual player volume/mute commands
        public EventHandler<SdkPlayerState>? PlayerStateHandler { get; set; }
        // SDK 7.2.1: Handler for server-cleared artwork
        public EventHandler<ArtworkClearedEventArgs>? ArtworkClearedHandler { get; set; }
        // Flag to prevent feedback loops when updating server
        public bool IsUpdatingFromServer { get; set; }
    }

    /// <summary>
    /// Tracks reconnection state for a player.
    /// </summary>
    private record ReconnectionState(
        PlayerConfiguration Config,
        int RetryCount = 0,
        DateTime? NextRetryTime = null,
        bool WasUserStopped = false,
        bool MdnsOnly = false,
        PlayerContext? HandshakePlayer = null
    );

    /// <summary>
    /// Holds SDK components created during player setup.
    /// Used internally to pass components between helper methods.
    /// </summary>
    private record PlayerComponents(
        ClientCapabilities Capabilities,
        IClockSynchronizer ClockSync,
        IAudioPlayer Player,
        IAudioPipeline Pipeline,
        ISendspinClient Client,
        DeviceCapabilities? DeviceCapabilities
    );

    public PlayerManagerService(
        ILogger<PlayerManagerService> logger,
        ILoggerFactory loggerFactory,
        ConfigurationService config,
        EnvironmentService environment,
        IHubContext<PlayerStatusHub> hubContext,
        VolumeCommandRunner volumeRunner,
        BackendFactory backendFactory,
        TriggerService triggerService,
        IServiceProvider serviceProvider,
        VersionService versionService,
        PulseAudioSubscriptionService? subscriptionService = null)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _config = config;
        _environment = environment;
        _hubContext = hubContext;
        _volumeRunner = volumeRunner;
        _backendFactory = backendFactory;
        _triggerService = triggerService;
        _serviceProvider = serviceProvider;
        _versionService = versionService;
        _subscriptionService = subscriptionService;
        _localBufferCapacityMs = environment.BufferSeconds * 1000;
        _logger.LogInformation("Audio buffer capacity: {BufferMs}ms ({BufferSeconds}s)",
            _localBufferCapacityMs, environment.BufferSeconds);
        _serverDiscovery = new MdnsServerDiscovery(
            loggerFactory.CreateLogger<MdnsServerDiscovery>());

        // Subscribe to device change events for auto-reconnect and UI updates
        if (_subscriptionService != null)
        {
            _subscriptionService.SinkAppeared += OnSinkAppeared;
            _subscriptionService.SinkDisappeared += OnSinkDisappeared;
        }
    }

    /// <summary>
    /// Initializes audio device hardware volumes to a safe level (80% or configured max).
    /// Called by StartupOrchestrator during background initialization.
    /// Only devices assigned to a player (or with a configured MaxVolume in devices.yaml)
    /// are touched; unmanaged system/Bluetooth sinks are left alone (#219).
    /// </summary>
    public async Task InitializeHardwareAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Initializing hardware volumes to {Volume}%...", HardwareVolumePercent);

        try
        {
            var devices = _backendFactory.GetOutputDevices().ToList();

            if (devices.Count == 0)
            {
                _logger.LogWarning("No audio output devices found for volume initialization");
                return;
            }

            _logger.LogInformation("Found {Count} audio output device(s)", devices.Count);

            // Track all devices with identifiers for persistence
            var newDevicesFound = false;
            foreach (var device in devices)
            {
                if (device.Identifiers != null)
                {
                    var deviceKey = ConfigurationService.GenerateDeviceKey(device);
                    if (_config.EnsureDeviceTracked(deviceKey, device))
                    {
                        newDevicesFound = true;
                    }
                }
            }

            // Save once if any new devices were discovered
            if (newDevicesFound)
            {
                _config.SaveDevices();
            }

            // Get device configurations to check for volume limits
            var deviceConfigs = _config.GetAllDeviceConfigurations();

            // #219: Only initialize hardware volume on devices the add-on actually manages
            // (assigned to a player, or with an explicit configured max). Previously every
            // output sink was forced to 80%, which clobbered the user's system/Bluetooth
            // volumes that the add-on has no business touching.
            var assignedDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var playerConfig in _config.Players.Values)
            {
                if (string.IsNullOrEmpty(playerConfig.Device))
                {
                    // Player targets the system default device.
                    var defaultDevice = _backendFactory.GetDefaultDevice();
                    if (defaultDevice != null)
                    {
                        assignedDeviceIds.Add(defaultDevice.Id);
                    }
                    continue;
                }

                assignedDeviceIds.Add(playerConfig.Device);
                var resolved = _backendFactory.GetDevice(playerConfig.Device);
                if (resolved != null)
                {
                    assignedDeviceIds.Add(resolved.Id);
                }
            }

            foreach (var device in devices)
            {
                try
                {
                    // Determine volume to apply: configured max wins; otherwise the default
                    // clamp applies ONLY to player-assigned devices (#219).
                    var deviceKey = ConfigurationService.GenerateDeviceKey(device);
                    int volumeToApply;
                    string volumeSource;

                    if (deviceConfigs.TryGetValue(deviceKey, out var config) && config.MaxVolume.HasValue)
                    {
                        // User has explicitly configured a max volume - honor it
                        volumeToApply = config.MaxVolume.Value;
                        volumeSource = "configured max";
                    }
                    else if (assignedDeviceIds.Contains(device.Id))
                    {
                        // Device is assigned to a player - apply the default safety clamp
                        volumeToApply = HardwareVolumePercent;
                        volumeSource = "default (player-assigned)";
                    }
                    else
                    {
                        // Not managed by any player and no configured limit - leave it alone
                        // so we don't clobber the user's system/Bluetooth volumes (#219).
                        _logger.LogDebug("VOLUME [Init] Device '{Name}' ({Id}): skipped (not assigned to a player)",
                            device.Name, device.Id);
                        continue;
                    }

                    var success = await _backendFactory.SetVolumeAsync(device.Id, volumeToApply, cancellationToken);
                    if (success)
                    {
                        _logger.LogInformation("VOLUME [Init] Device '{Name}' ({Id}): set to {Volume}% ({Source})",
                            device.Name, device.Id, volumeToApply, volumeSource);
                    }
                    else
                    {
                        _logger.LogWarning("VOLUME [Init] Device '{Name}' ({Id}): failed to set volume",
                            device.Name, device.Id);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "VOLUME [Init] Device '{Name}' ({Id}): error setting volume",
                        device.Name, device.Id);
                }
            }

            _logger.LogInformation("Hardware volume initialization complete");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to initialize hardware volumes (non-fatal)");
        }
    }

    /// <summary>
    /// Autostarts configured players and begins the background reconnection task.
    /// Called by StartupOrchestrator during background initialization.
    /// </summary>
    public async Task AutostartPlayersAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("PlayerManagerService starting...");

        // Autostart configured players (creates player objects; connections are async)
        var autostartPlayers = _config.GetAutostartPlayers();
        if (autostartPlayers.Count == 0)
        {
            _logger.LogInformation("No players configured for autostart");
        }
        else
        {
            _logger.LogInformation("Found {AutostartCount} players configured for autostart",
                autostartPlayers.Count);

            foreach (var playerConfig in autostartPlayers)
            {
                await TryAutostartPlayerAsync(playerConfig, cancellationToken);
            }
        }

        // Start background task: check for failed connections then run reconnection loop.
        // This runs AFTER the startup phase completes so the UI becomes usable immediately.
        _reconnectionCts = new CancellationTokenSource();
        _reconnectionTask = PostAutostartAndReconnectAsync(autostartPlayers, _reconnectionCts.Token);

        _logger.LogInformation("PlayerManagerService started with {PlayerCount} active players, {PendingCount} pending reconnection",
            _players.Count, _pendingReconnections.Count);
    }

    /// <summary>
    /// Background task that waits for initial connections to settle, then runs the reconnection loop.
    /// Runs after the startup "players" phase completes so the UI is immediately usable.
    /// </summary>
    private async Task PostAutostartAndReconnectAsync(
        IReadOnlyList<PlayerConfiguration> autostartPlayers,
        CancellationToken cancellationToken)
    {
        // Check for failed connections after mDNS discovery timeout
        if (autostartPlayers.Count > 0)
        {
            await CheckForFailedConnectionsAsync(autostartPlayers, cancellationToken);
        }

        // Then run the reconnection loop
        await ProcessReconnectionsAsync(cancellationToken);
    }

    /// <summary>
    /// Attempts to autostart a single player.
    /// </summary>
    private async Task TryAutostartPlayerAsync(PlayerConfiguration playerConfig, CancellationToken cancellationToken)
    {
        // Check if player has no device configured - don't start, show Error state
        if (string.IsNullOrEmpty(playerConfig.Device) && playerConfig.PortAudioDeviceIndex == null)
        {
            _logger.LogWarning(
                "Player {PlayerName} has no audio device configured. " +
                "Assign a device to start playback.",
                playerConfig.Name);
            // Don't queue for reconnection - this is a config issue, not device loss
            // Player will show in Error state via GetAllPlayers()
            return;
        }

        _logger.LogDebug(
            "Autostarting player {PlayerName} on device {Device} with server {Server}",
            playerConfig.Name,
            playerConfig.PortAudioDeviceIndex?.ToString() ?? playerConfig.Device ?? "(default)",
            playerConfig.Server ?? "(auto-discover)");

        try
        {
            var request = new PlayerCreateRequest
            {
                Name = playerConfig.Name,
                Device = playerConfig.PortAudioDeviceIndex?.ToString() ?? playerConfig.Device,
                ClientId = ClientIdGenerator.Generate(playerConfig.Name),
                ServerUrl = playerConfig.Server,
                Volume = playerConfig.Volume ?? 100,
                DelayMs = playerConfig.OutputDelayMs ?? 0,
                AdvertisedFormat = playerConfig.AdvertisedFormat,
                Persist = false // Already persisted, don't re-save
            };

            await CreatePlayerAsync(request, cancellationToken);
            _logger.LogInformation("Player {PlayerName} autostarted successfully", playerConfig.Name);
        }
        catch (ArgumentException ex)
        {
            // Check if this is a "device not found" error - these can be auto-recovered
            // when the device is plugged in later
            if (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(ex,
                    "Player {PlayerName} failed to start - device not available: {Message}. " +
                    "Player will auto-start when device is connected.",
                    playerConfig.Name, ex.Message);

                // Queue for device reconnection so player auto-starts when device appears
                _devicePendingPlayers[playerConfig.Name] = new DevicePendingState(
                    Config: playerConfig,
                    DeviceConfig: null, // No device config yet - will use exact sink name match
                    LostAt: DateTime.UtcNow,
                    WasPlaying: false);
            }
            else
            {
                // Other configuration errors (invalid settings, etc.) - let user fix config
                _logger.LogError(ex,
                    "Player {PlayerName} failed to start due to configuration error: {Message}. " +
                    "Player will remain in error state until manually fixed.",
                    playerConfig.Name, ex.Message);
            }
        }
        catch (Exception ex)
        {
            // Network/server issues - queue for reconnection
            _logger.LogWarning(ex,
                "Failed to autostart player {PlayerName}, queuing for reconnection. Device: {Device}, Server: {Server}",
                playerConfig.Name,
                playerConfig.Device ?? "(default)",
                playerConfig.Server ?? "(auto-discover)");

            QueueForReconnection(playerConfig, mdnsOnly: string.IsNullOrEmpty(playerConfig.Server));
        }
    }

    /// <summary>
    /// Waits for mDNS discovery to complete and queues any players that failed to connect.
    /// </summary>
    private async Task CheckForFailedConnectionsAsync(
        IReadOnlyList<PlayerConfiguration> autostartPlayers,
        CancellationToken cancellationToken)
    {
        // Wait for all mDNS discovery attempts to complete (6s timeout + 2s buffer)
        _logger.LogDebug("Waiting for connection attempts to complete...");
        await Task.Delay(8000, cancellationToken);

        foreach (var playerConfig in autostartPlayers)
        {
            if (_players.TryGetValue(playerConfig.Name, out var context))
            {
                // Queue for reconnection if player is in error state and never connected
                if (context.State == Models.PlayerState.Error && context.ConnectedAt == null && !context.IncompatibleServer)
                {
                    var isMdnsOnly = string.IsNullOrEmpty(playerConfig.Server);
                    _logger.LogWarning(
                        isMdnsOnly
                            ? "Player '{PlayerName}' waiting for mDNS discovery (no server configured)"
                            : "Player '{PlayerName}' failed to connect during autostart, queuing for reconnection",
                        playerConfig.Name);
                    QueueForReconnection(playerConfig, mdnsOnly: isMdnsOnly);
                }
            }
        }
    }

    /// <summary>
    /// Gracefully stops all players and the reconnection task.
    /// Called by StartupOrchestrator during shutdown.
    /// </summary>
    public async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("PlayerManagerService stopping with {PlayerCount} active players, {PendingCount} pending reconnection...",
            _players.Count, _pendingReconnections.Count);

        // Stop reconnection task first
        _reconnectionCts?.Cancel();
        if (_reconnectionTask != null)
        {
            try
            {
                await _reconnectionTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Reconnection task did not stop in time");
            }
            catch (OperationCanceledException) { }
        }
        _pendingReconnections.Clear();

        var playerNames = _players.Keys.ToList();
        foreach (var name in playerNames)
        {
            _logger.LogDebug("Stopping player {PlayerName}...", name);
        }

        // On service shutdown, fully dispose all players
        var tasks = playerNames.Select(name => RemoveAndDisposePlayerAsync(name)).ToArray();
        await Task.WhenAll(tasks);

        _logger.LogInformation("PlayerManagerService stopped, all players disposed");
    }

    /// <summary>
    /// Validates a player name to ensure it meets security and format requirements.
    /// </summary>
    /// <param name="name">The player name to validate.</param>
    /// <param name="errorMessage">Error message if validation fails.</param>
    /// <returns>True if the player name is valid.</returns>
    public static bool ValidatePlayerName(string? name, out string? errorMessage)
    {
        errorMessage = null;

        // Check for null or empty
        if (string.IsNullOrWhiteSpace(name))
        {
            errorMessage = "Player name cannot be empty or whitespace-only.";
            return false;
        }

        // Check maximum length
        if (name.Length > MaxPlayerNameLength)
        {
            errorMessage = $"Player name exceeds maximum length of {MaxPlayerNameLength} characters.";
            return false;
        }

        // Validate against allowed character pattern (no control characters)
        if (!ValidPlayerNamePattern.IsMatch(name))
        {
            errorMessage = "Player name cannot contain control characters.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Creates and starts a new player with the given configuration.
    /// </summary>
    public async Task<PlayerResponse> CreatePlayerAsync(PlayerCreateRequest request, CancellationToken ct = default)
    {
        // Validate player name
        if (!ValidatePlayerName(request.Name, out var nameError))
        {
            throw new ArgumentException(nameError, nameof(request.Name));
        }

        // Early disposed check before expensive setup
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PlayerManagerService));
        }

        // Validate device if specified
        if (!_backendFactory.ValidateDevice(request.Device, out var deviceError))
        {
            throw new ArgumentException(deviceError);
        }

        _logger.LogInformation("Creating player '{Name}' with device '{Device}'",
            request.Name, request.Device ?? "default");

        try
        {
            // Phase 1: Create all SDK components
            var existingId = _config.GetPlayer(request.Name)?.IdentityId ?? request.IdentityId;
            var identityId = existingId ?? Guid.NewGuid();
            var components = CreateSdkComponents(request, identityId);

            // Phase 2: Create config and context
            var config = new PlayerConfig
            {
                Name = request.Name,
                DeviceId = request.Device,
                ClientId = request.ClientId ?? GenerateClientId(request.Name),
                ServerUrl = request.ServerUrl,
                Volume = request.Volume,
                DelayMs = OutputDelay.Clamp(request.DelayMs),
                AdvertisedFormat = request.AdvertisedFormat
            };

            var cts = new CancellationTokenSource();

            // Cache device info at creation time for stats display
            // This avoids running pactl every 250ms when stats panel is open
            // Note: refreshed when pipeline starts playing (PulseAudio may reconfigure sink rate)
            var cachedDevice = !string.IsNullOrEmpty(request.Device)
                ? _backendFactory.GetDevice(request.Device)
                : null;

            var context = new PlayerContext(
                components.Client,
                identityId,
                components.Pipeline,
                components.Player,
                components.ClockSync,
                components.Capabilities,
                config,
                DateTime.UtcNow,
                cts,
                components.DeviceCapabilities)
            {
                State = Models.PlayerState.Created,
                InitialVolume = request.Volume,
                CachedDevice = cachedDevice
            };

            // Phase 3: Wire up events
            WireEvents(request.Name, context);

            // Register before persisting: a duplicate must not overwrite or remove the winner's identity.
            if (!_players.TryAdd(request.Name, context))
            {
                await HandleRegistrationFailureAsync(request.Name, context);
                if (!existingId.HasValue)
                    PlayerIdentity.Delete(_environment.ConfigPath, identityId);
                throw new EntityAlreadyExistsException("Player", request.Name);
            }

            if (request.Persist)
            {
                var persistConfig = new PlayerConfiguration
                {
                    IdentityId = identityId,
                    Name = request.Name,
                    Device = request.Device ?? "",
                    Provider = "sendspin",
                    Autostart = true,
                    OutputDelayMs = OutputDelay.Clamp(request.DelayMs),
                    Server = request.ServerUrl,
                    Volume = request.Volume,
                    AdvertisedFormat = request.AdvertisedFormat
                };
                _config.SetPlayer(request.Name, persistConfig);
                if (!_config.Save())
                {
                    await RemoveAndDisposePlayerAsync(request.Name);
                    if (!existingId.HasValue)
                        _config.DeletePlayer(request.Name);
                    throw new IOException("Cannot persist the player identity. Check players.yaml permissions.");
                }
                _logger.LogDebug("Persisted configuration for player '{Name}'", request.Name);
            }

            // Phase 6: Initialize and start connection
            InitializeAndConnectPlayer(request.Name, context, request.DelayMs);

            return CreateResponse(request.Name, context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create player '{Name}'", request.Name);
            throw;
        }
    }

    /// <summary>
    /// Creates all SDK components needed for a player.
    /// </summary>
    /// <param name="request">The player creation request.</param>
    /// <param name="identityId">Stable key for the player's private storage.</param>
    /// <returns>Record containing all SDK components.</returns>
    private PlayerComponents CreateSdkComponents(PlayerCreateRequest request, Guid identityId)
    {
        var (identity, pairings) = PlayerIdentity.Open(_environment.ConfigPath, identityId);
        // Probe device capabilities: drives both format advertisement and Stats for Nerds reporting
        var deviceCapabilities = ResolveDeviceCapabilities(request.Device);

        // Advertise the preference first, not as a client/state override: MA can still select
        // another advertised format and the SDK handles an in-place stream/start.
        var audioFormats = BuildAdvertisedFormats(request.Name, request.AdvertisedFormat, deviceCapabilities);

        // Create capabilities with player role
        var clientCapabilities = PlaybackCapabilities(request, audioFormats, _localBufferCapacityMs, _versionService);

        // Create clock synchronizer with player-prefixed logger for debugging
        var clockSync = new KalmanClockSynchronizer(
            _loggerFactory.CreatePlayerLogger<KalmanClockSynchronizer>(request.Name));

        // Create audio player using the appropriate backend
        var player = _backendFactory.CreatePlayer(request.Device, _loggerFactory);

        // Create audio pipeline with proper factories (player-prefixed loggers for debugging)
        var decoderFactory = new AudioDecoderFactory();
        // Lifecycle work can queue behind another start. Match the announcement by identity,
        // not buffer.Format (the SDK can reuse a previous stream's buffer).
        var starts = new ConditionalWeakTable<AudioFormat, Stopwatch>();
        AudioPipeline? pipeline = null;
        Stopwatch? startup = null;
        long beforeOutputMs = 0;
        pipeline = new AudioPipeline(
            _loggerFactory.CreatePlayerLogger<AudioPipeline>(request.Name),
            decoderFactory,
            clockSync,
            bufferFactory: (format, sync) =>
            {
                var buffer = new TimedAudioBuffer(
                    format,
                    sync,
                    bufferCapacityMs: _localBufferCapacityMs,
                    syncOptions: PulseAudioSyncOptions);
                buffer.TargetBufferMilliseconds = PlaybackStartThresholdMs;
                return buffer;
            },
            playerFactory: () =>
            {
                startup = null;
                if (pipeline?.CurrentFormat is { } format && starts.TryGetValue(format, out startup))
                {
                    beforeOutputMs = startup.ElapsedMilliseconds;
                    starts.Remove(format);
                }
                return player;
            },
            sourceFactory: (buffer, timeFunc) =>
            {
                var source = new BufferedAudioSampleSource(
                    buffer,
                    timeFunc,
                    _loggerFactory.CreatePlayerLogger<BufferedAudioSampleSource>(request.Name));
                if (startup is { } timer)
                    source.TrackStartup(() => timer.ElapsedMilliseconds, beforeOutputMs);
                return source;
            },
            waitForConvergence: true,
            convergenceTimeoutMs: 1000);

        // The dial client owns its connection. Recovery stays with our mDNS reconnect queue.
        var client = SendspinClientService.CreateForDial(_loggerFactory, new SendspinClientOptions
        {
            Identity = identity,
            PairingRecordStore = pairings,
            ClockSynchronizer = clockSync,
            Capabilities = clientCapabilities,
            AudioPipeline = pipeline
        }, new ConnectionOptions { AutoReconnect = false });
        client.StreamStartReceived += (_, payload) =>
        {
            if (payload.Format is { } format)
                starts.AddOrUpdate(format, Stopwatch.StartNew());
        };

        return new PlayerComponents(
            clientCapabilities,
            clockSync,
            player,
            pipeline,
            client,
            deviceCapabilities);
    }

    // MA only auto-approves guest playback when no advertised role requires pairing.
    internal static ClientCapabilities PlaybackCapabilities(PlayerCreateRequest request,
        List<AudioFormat> formats, int capacityMs, VersionService version) => new()
        {
            UnpairedAccessEnabled = true,
            ClientName = request.Name,
            Roles = ["controller@v1", "player@v1", "metadata@v1"],
            AudioFormats = formats,
            AudioBufferCapacityMs = capacityMs,
            InitialVolume = request.Volume,
            InitialMuted = false,
            Manufacturer = "MultiRoom-Audio",
            ProductName = version.ModelString,
            SoftwareVersion = version.SoftwareVersion
        };

    /// <summary>
    /// Cleans up an unregistered context without touching the existing player.
    /// </summary>
    /// <param name="name">Player name.</param>
    /// <param name="context">Player context to dispose.</param>
    private async Task HandleRegistrationFailureAsync(string name, PlayerContext context)
    {
        _logger.LogWarning("Race condition: player '{Name}' was created by another thread", name);

        UnwireEvents(context);
        context.Cts.Cancel();

        try
        {
            await DisposePlayerContextAsync(context);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error disposing orphaned context for '{Name}'", name);
        }
    }

    /// <summary>
    /// Initializes a registered player and starts its connection.
    /// Called after the player has been successfully added to _players.
    /// </summary>
    /// <param name="name">Player name.</param>
    /// <param name="context">Player context.</param>
    /// <param name="delayMs">Output delay in milliseconds.</param>
    private void InitializeAndConnectPlayer(string name, PlayerContext context, int delayMs)
    {
        // Apply startup volume locally - player is authoritative for its own volume
        // Hardware volume is set to 80% on container startup to avoid clipping.
        // The pipeline owns the gain: it stores the level and re-applies it on every stream start.
        context.Pipeline.SetVolume(context.Config.Volume);
        _logger.LogInformation("VOLUME [Create] Player '{Name}': startup volume {Volume}% applied locally",
            name, context.Config.Volume);

        // Apply output delay from user configuration (see OutputDelay for the spec convention).
        context.ClockSync.OutputDelayMs = OutputDelay.ToOutputDelayMs(OutputDelay.Clamp(delayMs));
        if (delayMs != 0)
        {
            _logger.LogInformation("Output delay for '{Name}': {DelayMs}ms", name, delayMs);
        }

        // Start HID button reader if enabled for this device
        var deviceId = context.Config.DeviceId;
        if (!string.IsNullOrEmpty(deviceId))
        {
            var hidService = _serviceProvider.GetService<HidButtonService>();
            hidService?.StartHidReaderForPlayer(deviceId, name);
        }

        // Start connection in background with proper error handling
        FireAndForget(
            ConnectPlayerWithErrorHandlingAsync(name, context, context.Cts.Token),
            $"Connection setup for player '{name}'", _logger);

        // Broadcast status update to all clients
        FireAndForget(BroadcastStatusAsync(), $"Status broadcast after creating player '{name}'", _logger);
    }

    /// <summary>
    /// Creates multiple players in a batch operation.
    /// Validates all players, saves configurations, and starts them.
    /// </summary>
    /// <param name="players">The list of players to create.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Result containing lists of created, started, and failed players.</returns>
    public async Task<BatchCreatePlayersResult> BatchCreatePlayersAsync(
        List<BatchPlayerRequest> players,
        CancellationToken ct = default)
    {
        var created = new List<string>();
        var started = new List<string>();
        var failed = new List<BatchPlayerFailure>();

        // Validate and create configurations for each player
        foreach (var playerReq in players)
        {
            try
            {
                // Validate player name is not empty
                if (string.IsNullOrWhiteSpace(playerReq.Name))
                {
                    failed.Add(new BatchPlayerFailure(playerReq.Name ?? "(empty)", "Player name is required"));
                    continue;
                }

                // Validate player name format
                if (!ValidatePlayerName(playerReq.Name, out var nameError))
                {
                    failed.Add(new BatchPlayerFailure(playerReq.Name, nameError!));
                    continue;
                }

                // Check if player already exists
                if (_config.PlayerExists(playerReq.Name))
                {
                    failed.Add(new BatchPlayerFailure(playerReq.Name, "Player already exists"));
                    continue;
                }

                // Create player configuration
                var playerConfig = new PlayerConfiguration
                {
                    Name = playerReq.Name,
                    Device = playerReq.Device ?? string.Empty,
                    Volume = playerReq.Volume ?? 75,
                    Autostart = playerReq.Autostart ?? true,
                    Provider = "sendspin"
                };

                _config.SetPlayer(playerReq.Name, playerConfig);
                created.Add(playerReq.Name);

                _logger.LogInformation("Created player configuration from batch: {PlayerName}", playerReq.Name);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to create player configuration {PlayerName}", playerReq.Name);
                failed.Add(new BatchPlayerFailure(playerReq.Name ?? "(unknown)", ex.Message));
            }
        }

        // Save all configurations at once
        if (created.Count > 0)
        {
            _config.Save();
        }

        // Start each created player
        // Note: Autostart won't trigger since the app is already running
        foreach (var playerName in created)
        {
            try
            {
                var playerConfig = _config.GetPlayer(playerName);
                if (playerConfig == null)
                    continue;

                var createRequest = new PlayerCreateRequest
                {
                    Name = playerName,
                    Device = playerConfig.Device,
                    Volume = playerConfig.Volume ?? 75,
                    AdvertisedFormat = playerConfig.AdvertisedFormat
                };

                await CreatePlayerAsync(createRequest, ct);
                started.Add(playerName);

                _logger.LogInformation("Started player from batch: {PlayerName}", playerName);
            }
            catch (Exception ex)
            {
                // Don't add to failed - the player was created (config saved), just not started
                // It will start on next restart
                _logger.LogWarning(ex, "Failed to start player {PlayerName} (config saved, will start on restart)", playerName);
            }
        }

        return new BatchCreatePlayersResult(created, started, failed);
    }

    /// <summary>
    /// Gets the current status of a player.
    /// </summary>
    public PlayerResponse? GetPlayer(string name)
    {
        // Check active players first
        if (_players.TryGetValue(name, out var context))
            return CreateResponse(name, context);

        // Check if player exists in config but failed to start
        if (!_config.Players.TryGetValue(name, out var config))
            return null;

        // Player is configured but not active (failed to start or was stopped)
        // Return a placeholder response so user can edit/delete/restart it
        var isPendingReconnection = _pendingReconnections.TryGetValue(name, out var reconnectState);
        var isDevicePending = _devicePendingPlayers.TryGetValue(name, out var deviceState);

        Models.PlayerState state;
        string errorMessage;

        if (isDevicePending)
        {
            state = Models.PlayerState.WaitingForDevice;
            errorMessage = "Waiting for audio device to reconnect...";
        }
        else if (isPendingReconnection && !reconnectState!.WasUserStopped)
        {
            if (reconnectState.MdnsOnly)
            {
                state = Models.PlayerState.WaitingForServer;
                errorMessage = "Waiting for mDNS discovery...";
            }
            else
            {
                state = Models.PlayerState.Reconnecting;
                errorMessage = $"Reconnecting... (attempt {reconnectState.RetryCount})";
            }
        }
        else
        {
            state = Models.PlayerState.Error;
            errorMessage = "Player not running. Device may be unavailable or misconfigured.";
        }

        var volume = config.Volume ?? 100;
        return new PlayerResponse(
            Name: name,
            State: state,
            Device: config.Device,
            ClientId: ClientIdGenerator.Generate(name),
            ServerUrl: config.Server,
            ServerName: null,
            ConnectedAddress: null,
            Volume: volume,
            StartupVolume: volume,
            IsMuted: false,
            DelayMs: config.OutputDelayMs ?? 0,
            OutputLatencyMs: 0,
            CreatedAt: DateTime.MinValue,
            ConnectedAt: null,
            ErrorMessage: errorMessage,
            IsClockSynced: false,
            Metrics: null,
            DeviceCapabilities: null,
            IsPendingReconnection: isPendingReconnection || isDevicePending,
            AutoResume: config.AutoResume,
            ReconnectionAttempts: isPendingReconnection ? reconnectState!.RetryCount : null,
            NextReconnectionAttempt: isPendingReconnection ? reconnectState!.NextRetryTime : null,
            AdvertisedFormat: config.AdvertisedFormat,
            CurrentTrack: null
        );
    }

    /// <summary>
    /// Gets all players, including those that failed to start.
    /// </summary>
    public PlayersListResponse GetAllPlayers()
    {
        var responses = new List<PlayerResponse>();

        // Get all configured players from config
        var configuredPlayers = _config.Players;

        foreach (var (name, config) in configuredPlayers)
        {
            if (_players.TryGetValue(name, out var context))
            {
                // Player is active - use live status
                responses.Add(CreateResponse(name, context));
            }
            else
            {
                // Player is configured but not active (failed to start or was stopped)
                // Check if it's pending device or server reconnection
                var isPendingReconnection = _pendingReconnections.TryGetValue(name, out var reconnectState);
                var isDevicePending = _devicePendingPlayers.ContainsKey(name);

                Models.PlayerState state;
                string errorMessage;

                if (isDevicePending)
                {
                    state = Models.PlayerState.WaitingForDevice;
                    errorMessage = "Waiting for audio device to reconnect...";
                }
                else if (isPendingReconnection && !reconnectState!.WasUserStopped)
                {
                    if (reconnectState.MdnsOnly)
                    {
                        state = Models.PlayerState.WaitingForServer;
                        errorMessage = "Waiting for mDNS discovery...";
                    }
                    else
                    {
                        state = Models.PlayerState.Reconnecting;
                        errorMessage = $"Reconnecting... (attempt {reconnectState.RetryCount})";
                    }
                }
                else if (string.IsNullOrEmpty(config.Device))
                {
                    state = Models.PlayerState.Error;
                    errorMessage = "No audio device configured. Assign a device to start playback.";
                }
                else
                {
                    state = Models.PlayerState.Error;
                    errorMessage = "Player not running. Device may be unavailable or misconfigured.";
                }

                // Return a placeholder response so user can edit/reconfigure it
                var volume = config.Volume ?? 100;
                responses.Add(new PlayerResponse(
                    Name: name,
                    State: state,
                    Device: config.Device,
                    ClientId: ClientIdGenerator.Generate(name),
                    ServerUrl: config.Server,
                    ServerName: null,        // Not connected, no server name yet
                    ConnectedAddress: null,  // Not connected, no address yet
                    Volume: volume,
                    StartupVolume: volume, // For non-running players, startup volume = config volume
                    IsMuted: false,
                    DelayMs: config.OutputDelayMs ?? 0,
                    OutputLatencyMs: 0,
                    CreatedAt: DateTime.MinValue,
                    ConnectedAt: null,
                    ErrorMessage: errorMessage,
                    IsClockSynced: false,
                    Metrics: null,
                    DeviceCapabilities: null,
                    IsPendingReconnection: isPendingReconnection || isDevicePending,
                    AutoResume: config.AutoResume,
                    ReconnectionAttempts: isPendingReconnection ? reconnectState!.RetryCount : null,
                    NextReconnectionAttempt: isPendingReconnection ? reconnectState!.NextRetryTime : null,
                    AdvertisedFormat: config.AdvertisedFormat,
                    CurrentTrack: null
                ));
            }
        }

        var players = responses
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new PlayersListResponse(players, players.Count);
    }

    /// <summary>
    /// Hot-switches the audio device for a player without stopping playback.
    /// </summary>
    public async Task<bool> SwitchDeviceAsync(string name, string? newDeviceId, CancellationToken ct = default)
    {
        if (!_players.TryGetValue(name, out var context))
            return false;

        // Validate new device
        if (!_backendFactory.ValidateDevice(newDeviceId, out var error))
        {
            throw new ArgumentException(error);
        }

        _logger.LogInformation("Hot-switching player '{Name}' to device '{Device}'",
            name, newDeviceId ?? "default");

        try
        {
            await context.Pipeline.SwitchDeviceAsync(newDeviceId, ct);
            context.Config.DeviceId = newDeviceId;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to switch device for player '{Name}'", name);
            throw;
        }
    }

    /// <summary>
    /// Sets the volume for a player (0-100).
    /// Updates local config and notifies server. Hardware volume is fixed at 80% on startup.
    /// </summary>
    public Task<bool> SetVolumeAsync(string name, int volume, CancellationToken ct = default)
    {
        if (!_players.TryGetValue(name, out var context))
            return Task.FromResult(false);

        volume = Math.Clamp(volume, 0, 100);
        _logger.LogInformation("VOLUME [Set] Player '{Name}': {Volume}%", name, volume);

        // 1. Update local config (always)
        context.Config.Volume = volume;

        // 2. Apply volume locally - player is authoritative for its own volume.
        // Go through the pipeline so its stored level (re-applied on every stream start) stays in sync.
        context.Pipeline.SetVolume(volume);

        // 3. Inform MA of our volume (command + state echo)
        if (IsPlayerInActiveState(context.State))
        {
            FireAndForget(async () =>
            {
                try
                {
                    // Prevent feedback loop with PlayerStateChanged handler
                    context.IsUpdatingFromServer = true;
                    // Command MA to update its displayed volume
                    await context.Client.SetVolumeAsync(volume);
                    // SDK 5.4.0 auto-acknowledges, but we still echo state for full sync
                    await context.Client.SendPlayerStateAsync(volume, context.Player.IsMuted, context.ClockSync.OutputDelayMs);
                    _logger.LogInformation("VOLUME [Sync] Player '{Name}': sent {Volume}% to MA",
                        name, volume);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to sync volume for '{Name}'", name);
                }
                finally
                {
                    context.IsUpdatingFromServer = false;
                }
            }, $"Volume sync for '{name}'", _logger);
        }

        // 4. Broadcast status update to all clients
        _ = BroadcastStatusAsync();

        // 5. Persist volume to config so it survives restarts
        _config.UpdatePlayerField(name, cfg => cfg.Volume = volume, save: true);

        return Task.FromResult(true);
    }


    /// <summary>
    /// Sets the mute state for a player.
    /// Applies software mute to the audio pipeline (not the hardware sink).
    /// Also syncs mute state to Music Assistant server.
    /// </summary>
    public bool SetMuted(string name, bool muted)
    {
        if (!_players.TryGetValue(name, out var context))
            return false;

        _logger.LogInformation("MUTE [UserToggle] Player '{Name}': {State}",
            name, muted ? "muted" : "unmuted");

        context.Pipeline.SetMuted(muted);
        context.Player.IsMuted = muted;
        context.LastMuteChangeAt = DateTime.UtcNow; // Track for grace period

        // Broadcast to UI immediately via SignalR
        FireAndForget(async () =>
        {
            var players = GetAllPlayers();
            await _hubContext.BroadcastStatusUpdateAsync(players);
            PlayersChanged?.Invoke();
        }, $"Mute broadcast for '{name}'", _logger);

        // Sync mute state to Music Assistant server (bidirectional sync)
        FireAndForget(async () =>
        {
            try
            {
                // Prevent feedback loop with PlayerStateChanged handler
                context.IsUpdatingFromServer = true;
                await context.Client.SendPlayerStateAsync(context.Config.Volume, muted, context.ClockSync.OutputDelayMs);
                context.LastConfirmedMuted = muted;
                _logger.LogInformation("MUTE [StateEcho] Player '{Name}': synced {State} to server",
                    name, muted ? "muted" : "unmuted");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to sync mute state for '{Name}'", name);
            }
            finally
            {
                context.IsUpdatingFromServer = false;
            }
        }, $"Mute state sync for '{name}'", _logger);

        return true;
    }

    /// <summary>
    /// Apply a hardware-initiated volume change (from HID buttons).
    /// Unlike SetVolumeAsync, this does NOT set the hardware volume (already changed by button press).
    /// It syncs the new volume to local state, Music Assistant, and broadcasts to clients.
    /// </summary>
    /// <param name="name">Player name.</param>
    /// <param name="volume">New volume percentage (0-100).</param>
    /// <returns>True if successful, false if player not found.</returns>
    public Task<bool> ApplyHardwareVolumeChangeAsync(string name, int volume)
    {
        if (!_players.TryGetValue(name, out var context))
            return Task.FromResult(false);

        volume = Math.Clamp(volume, 0, 100);
        _logger.LogInformation("VOLUME [Hardware] Player '{Name}': {Volume}% (from HID button)", name, volume);

        // 1. Update local config
        context.Config.Volume = volume;

        // 2. Apply volume locally - player is authoritative for its own volume.
        // Go through the pipeline so its stored level (re-applied on every stream start) stays in sync.
        context.Pipeline.SetVolume(volume);

        // 3. Inform MA of our volume
        if (IsPlayerInActiveState(context.State))
        {
            FireAndForget(async () =>
            {
                try
                {
                    context.IsUpdatingFromServer = true;
                    await context.Client.SetVolumeAsync(volume);
                    await context.Client.SendPlayerStateAsync(volume, context.Player.IsMuted, context.ClockSync.OutputDelayMs);
                    _logger.LogInformation("VOLUME [Hardware->MA] Player '{Name}': synced {Volume}% to MA",
                        name, volume);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to sync hardware volume for '{Name}'", name);
                }
                finally
                {
                    context.IsUpdatingFromServer = false;
                }
            }, $"Hardware volume sync for '{name}'", _logger);
        }

        // 4. Broadcast status update
        _ = BroadcastStatusAsync();

        // 5. Persist to config
        _config.UpdatePlayerField(name, cfg => cfg.Volume = volume, save: true);

        return Task.FromResult(true);
    }

    /// <summary>
    /// Apply a hardware-initiated mute change (from HID buttons).
    /// Unlike SetMuted, this is called when hardware mute button is pressed.
    /// Syncs to local state, Music Assistant, and broadcasts to clients.
    /// </summary>
    /// <param name="name">Player name.</param>
    /// <param name="muted">New mute state.</param>
    /// <returns>True if successful, false if player not found.</returns>
    public bool ApplyHardwareMuteChange(string name, bool muted)
    {
        if (!_players.TryGetValue(name, out var context))
            return false;

        _logger.LogInformation("MUTE [Hardware] Player '{Name}': {State} (from HID button)",
            name, muted ? "muted" : "unmuted");

        context.Pipeline.SetMuted(muted);
        context.Player.IsMuted = muted;

        // Sync mute state to Music Assistant server
        FireAndForget(async () =>
        {
            try
            {
                context.IsUpdatingFromServer = true;
                await context.Client.SendPlayerStateAsync(context.Config.Volume, muted, context.ClockSync.OutputDelayMs);
                context.LastConfirmedMuted = muted;
                _logger.LogInformation("MUTE [Hardware->MA] Player '{Name}': synced {State} to server",
                    name, muted ? "muted" : "unmuted");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to sync hardware mute for '{Name}'", name);
            }
            finally
            {
                context.IsUpdatingFromServer = false;
            }
        }, $"Hardware mute sync for '{name}'", _logger);

        // Broadcast status update
        _ = BroadcastStatusAsync();

        return true;
    }

    /// <summary>
    /// Sets the output delay for a player, compensating for delay downstream of the audio port.
    /// </summary>
    /// <param name="name">Player name.</param>
    /// <param name="delayMs">
    /// Output delay in milliseconds. Clamped to the spec's 0-5000; see <see cref="OutputDelay"/>.
    /// </param>
    /// <returns>The delay actually applied, or null if the player was not found.</returns>
    /// <remarks>
    /// Persists the applied value itself rather than leaving that to callers. Making persistence
    /// the caller's job is what let an offset set over MQTT apply to the running player and then
    /// silently revert on the next restart: <see cref="MqttService"/> holds
    /// <see cref="MqttConfigService"/> (broker settings), not <see cref="ConfigurationService"/>,
    /// so it had no way to persist even in principle. Writing the clamped value here also keeps an
    /// out-of-range request from surviving in config having never been the running value.
    /// </remarks>
    public int? SetDelayOffset(string name, int delayMs)
    {
        if (!_players.TryGetValue(name, out var context))
            return null;

        delayMs = OutputDelay.Clamp(delayMs);

        context.ClockSync.OutputDelayMs = OutputDelay.ToOutputDelayMs(delayMs);
        context.Config.DelayMs = delayMs;

        // Persist so the change survives a restart, whichever path asked for it.
        _config.UpdatePlayerField(name, c => c.OutputDelayMs = delayMs);

        // Re-anchor timing so the new delay applies to the already-buffered audio in place
        // (SDK 9.0.5+). This replaces a full player restart: with a server that transmits far
        // ahead of playback, restarting/clearing would stall for the whole transmit-ahead window
        // (tens of seconds of silence) while the buffer refills. Re-anchor preserves the buffer.
        context.Pipeline.ReanchorTiming();

        if (delayMs != 0)
        {
            _logger.LogInformation("Set output delay for '{Name}': {DelayMs}ms (timing re-anchored)", name, delayMs);
        }

        // Broadcast status update so UI reflects the change
        _ = BroadcastStatusAsync();

        return delayMs;
    }

    /// <summary>
    /// Starts a stopped player by recreating its connection.
    /// </summary>
    public async Task<PlayerResponse?> StartPlayerAsync(string name, CancellationToken ct = default)
    {
        if (!_players.TryGetValue(name, out var context))
            return null;

        // If already running, just return current state
        if (context.State == Models.PlayerState.Playing || context.State == Models.PlayerState.Connected ||
            context.State == Models.PlayerState.Buffering || context.State == Models.PlayerState.Connecting ||
            context.State == Models.PlayerState.Starting)
        {
            _logger.LogDebug("Player '{Name}' is already running (state={State})", name, context.State);
            return CreateResponse(name, context);
        }

        _logger.LogInformation("Starting player '{Name}'", name);

        // Use restart to recreate the player with fresh connections
        return await RestartPlayerAsync(name, ct);
    }

    /// <summary>
    /// Stops a player but keeps it in the dictionary for restart.
    /// The player will show as "Stopped" in the UI.
    /// </summary>
    public async Task<bool> StopPlayerAsync(string name)
    {
        if (_disposed)
            return false;

        if (!_players.TryGetValue(name, out var context))
            return false;

        // Cancel first so an in-flight handshake cannot schedule another retry.
        context.Cts.Cancel();
        if (context.IncompatibleServer)
        {
            RemoveFromReconnectionQueue(name);
            context.ErrorMessage = null;
        }
        else if (_pendingReconnections.TryGetValue(name, out var reconnectState))
        {
            _pendingReconnections.TryUpdate(name, reconnectState with { WasUserStopped = true }, reconnectState);
        }

        // Already stopped?
        if (context.State == Models.PlayerState.Stopped)
        {
            _logger.LogDebug("Player '{Name}' is already stopped", name);
            return true;
        }

        _logger.LogInformation("Stopping player '{Name}' (user-initiated)", name);

        // Stop HID button reader for this player
        var deviceId = context.Config.DeviceId;
        if (!string.IsNullOrEmpty(deviceId))
        {
            var hidService = _serviceProvider.GetService<HidButtonService>();
            hidService?.StopHidReaderForPlayer(deviceId, name);
        }

        try
        {
            context.State = Models.PlayerState.Stopped;

            // Stop pipeline and disconnect, but don't remove from dictionary
            try
            {
                await context.Pipeline.StopAsync().WaitAsync(DisposalTimeout);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Timeout stopping pipeline for player '{Name}'", name);
            }

            try
            {
                await context.Client.DisconnectAsync("user_request").WaitAsync(DisposalTimeout);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Timeout disconnecting player '{Name}'", name);
            }

            _logger.LogInformation("Player '{Name}' stopped (config preserved)", name);

            // Broadcast status update to all clients
            _ = BroadcastStatusAsync();

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping player '{Name}'", name);
            context.State = Models.PlayerState.Error;
            context.ErrorMessage = ex.Message;

            _ = BroadcastStatusAsync();

            return true; // Still consider it stopped
        }
    }

    /// <summary>
    /// Removes a player from the dictionary and disposes all resources.
    /// </summary>
    private async Task<bool> RemoveAndDisposePlayerAsync(string name)
    {
        if (_disposed)
            return false;

        if (!_players.TryRemove(name, out var context))
            return false;

        if (context.IncompatibleServer)
            RemoveFromReconnectionQueue(name);

        _logger.LogInformation("Removing and disposing player '{Name}'", name);

        // Stop HID button reader for this player
        var deviceId = context.Config.DeviceId;
        if (!string.IsNullOrEmpty(deviceId))
        {
            var hidService = _serviceProvider.GetService<HidButtonService>();
            hidService?.StopHidReaderForPlayer(deviceId, name);
        }

        try
        {
            // Unsubscribe event handlers FIRST to prevent:
            // 1. Memory leaks from handler closures holding context references
            // 2. Events firing during disposal that access disposed objects
            UnwireEvents(context);

            context.Cts.Cancel();

            await context.Client.DisconnectAsync("user_request").WaitAsync(DisposalTimeout);
            await context.Pipeline.StopAsync().WaitAsync(DisposalTimeout);
            await DisposePlayerContextAsync(context);

            _logger.LogInformation("Player '{Name}' removed and disposed", name);

            // Broadcast status update to all clients
            _ = BroadcastStatusAsync();

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disposing player '{Name}'", name);

            // Still broadcast since player was removed from dictionary
            _ = BroadcastStatusAsync();

            return true;
        }
    }

    /// <summary>
    /// Deletes a player completely (stops, removes from runtime, and removes from config).
    /// </summary>
    public async Task<bool> DeletePlayerAsync(string name)
    {
        if (_disposed)
            return false;

        // Remove from reconnection queue first
        RemoveFromReconnectionQueue(name);

        // Remove from device pending queue
        _devicePendingPlayers.TryRemove(name, out _);

        // Remove active player if it exists
        var identityId = _players.GetValueOrDefault(name)?.IdentityId;
        var removedActive = await RemoveAndDisposePlayerAsync(name);

        // Also remove from configuration
        var removedConfig = _config.DeletePlayer(name);
        if (removedConfig)
        {
            _config.Save();
            _logger.LogInformation("Deleted player configuration: {Name}", name);
        }

        if (removedActive && !removedConfig && identityId.HasValue)
            PlayerIdentity.Delete(_environment.ConfigPath, identityId.Value);

        // Return true if either the active player or config was removed
        return removedActive || removedConfig;
    }

    /// <summary>
    /// Restarts a player (disposes old resources and recreates with same config).
    /// </summary>
    public async Task<PlayerResponse?> RestartPlayerAsync(string name, CancellationToken ct = default)
    {
        if (_disposed)
            return null;

        if (!_players.TryGetValue(name, out var context))
            return null;

        var config = context.Config;

        // Get startup volume from persisted config (NOT runtime volume)
        // This ensures MA learns the correct preference on reconnection
        var startupVolume = _config.Players.TryGetValue(name, out var persistedConfig)
            ? persistedConfig.Volume ?? 100
            : config.Volume;

        // Get advertised format from persisted config
        var advertisedFormat = persistedConfig?.AdvertisedFormat ?? config.AdvertisedFormat;

        // Fully remove and dispose old player
        await RemoveAndDisposePlayerAsync(name);

        var request = new PlayerCreateRequest
        {
            Name = config.Name,
            Device = config.DeviceId,
            // MQTT discovery follows the name; the Sendspin identity does not.
            ClientId = ClientIdGenerator.Generate(config.Name),
            IdentityId = context.IdentityId,
            ServerUrl = config.ServerUrl,
            Volume = startupVolume,  // Use startup volume, not runtime volume
            DelayMs = config.DelayMs,
            AdvertisedFormat = advertisedFormat,
            Persist = false // Already persisted
        };

        return await CreatePlayerAsync(request, ct);
    }

    /// <summary>
    /// Pauses playback for a player.
    /// </summary>
    /// <param name="name">The name of the player to pause.</param>
    /// <returns>True if the player was found and paused, false if not found.</returns>
    public bool PausePlayer(string name)
    {
        if (_players.TryGetValue(name, out var context))
        {
            context.Player.Pause();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Resumes playback for a player.
    /// </summary>
    /// <param name="name">The name of the player to resume.</param>
    /// <returns>True if the player was found and resumed, false if not found.</returns>
    public bool ResumePlayer(string name)
    {
        if (_players.TryGetValue(name, out var context))
        {
            context.Player.Play();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Renames a player to a new name.
    /// Updates both the runtime state and persisted configuration.
    /// </summary>
    /// <param name="currentName">The current name of the player.</param>
    /// <param name="newName">The new name for the player.</param>
    /// <returns>True if the rename was successful, false if the player was not found.</returns>
    public bool RenamePlayer(string currentName, string newName)
    {
        // Validate new name (can happen outside lock)
        if (!ValidatePlayerName(newName, out var nameError))
        {
            throw new ArgumentException(nameError, nameof(newName));
        }

        // Early return for same name (no lock needed)
        if (currentName == newName)
        {
            return _players.ContainsKey(currentName);
        }

        // Early disposed check
        if (_disposed)
        {
            return false;
        }

        // Lock for the entire rename operation to make it atomic
        // This prevents race conditions where another thread creates a player
        // with newName between our check and the add
        lock (_playersLock)
        {
            // Re-check disposed inside lock
            if (_disposed)
            {
                return false;
            }

            // Check if new name already exists
            if (_players.ContainsKey(newName))
            {
                throw new EntityAlreadyExistsException("Player", newName);
            }

            // Get the player context
            if (!_players.TryGetValue(currentName, out var context))
            {
                return false;
            }

            _logger.LogInformation("Renaming player '{OldName}' to '{NewName}'", currentName, newName);

            // Atomic rename: remove old and add new within lock
            if (!_players.TryRemove(currentName, out _))
            {
                return false;
            }

            // Update the config name
            context.Config.Name = newName;

            // Add with new name - this will succeed since we verified
            // newName doesn't exist and we hold the lock
            _players[newName] = context;
            if (context.IncompatibleServer && _pendingReconnections.TryRemove(currentName, out var retry))
                _pendingReconnections[newName] = retry;
        }

        // Config update and broadcast can happen outside lock (I/O operations)
        if (_config.RenamePlayer(currentName, newName))
        {
            _config.Save();
            _logger.LogDebug("Persisted rename for player '{OldName}' -> '{NewName}'", currentName, newName);
        }

        _ = BroadcastStatusAsync();

        _logger.LogInformation("Player renamed from '{OldName}' to '{NewName}'", currentName, newName);
        return true;
    }

    /// <summary>
    /// Wrapper method for ConnectPlayerAsync that ensures all exceptions are caught and logged.
    /// This prevents fire-and-forget tasks from losing exceptions.
    /// </summary>
    private async Task ConnectPlayerWithErrorHandlingAsync(string name, PlayerContext context, CancellationToken ct)
    {
        try
        {
            await ConnectPlayerAsync(name, context, ct);
        }
        catch (Exception ex)
        {
            // This should not normally be reached since ConnectPlayerAsync has its own error handling,
            // but we catch here as a safety net to ensure no exceptions are lost
            _logger.LogError(ex, "Unhandled exception during player '{Name}' connection", name);
            context.State = Models.PlayerState.Error;
            context.ErrorMessage = ex.Message;
            _ = BroadcastStatusAsync();
        }
    }

    /// <summary>
    /// Gets a cached server URI or performs mDNS discovery.
    /// Uses caching and locking to avoid race conditions when multiple players
    /// are created simultaneously.
    /// </summary>
    internal async Task<Uri> GetOrDiscoverServerAsync(CancellationToken ct, LogLevel discoveryLevel = LogLevel.Information)
    {
        // Quick check without lock
        if (_cachedServerUri != null && DateTime.UtcNow < _cachedServerUriExpiry)
        {
            _logger.LogDebug("Using cached server URI: {Uri}", _cachedServerUri);
            return _cachedServerUri;
        }

        // Acquire lock to serialize discovery requests
        await _discoveryLock.WaitAsync(ct);
        try
        {
            // Double-check after acquiring lock (another thread may have discovered)
            if (_cachedServerUri != null && DateTime.UtcNow < _cachedServerUriExpiry)
            {
                _logger.LogDebug("Using cached server URI (after lock): {Uri}", _cachedServerUri);
                return _cachedServerUri;
            }

            _logger.Log(discoveryLevel, "Discovering Sendspin servers via mDNS...");

            // Defensive timeout wrapper - ensures we don't hang indefinitely even if
            // the SDK's ScanAsync doesn't properly respect the timeout parameter
            var scanTask = _serverDiscovery.ScanAsync(MdnsDiscoveryTimeout, ct);
            var timeoutTask = Task.Delay(MdnsDiscoveryTimeout.Add(TimeSpan.FromSeconds(1)), ct);

            var completedTask = await Task.WhenAny(scanTask, timeoutTask);
            if (completedTask == timeoutTask)
            {
                throw new TimeoutException($"mDNS server discovery timed out after {MdnsDiscoveryTimeout.TotalSeconds + 1} seconds");
            }

            var servers = await scanTask;
            var server = servers.FirstOrDefault()
                ?? throw new InvalidOperationException("No Sendspin servers found via mDNS discovery");

            // Construct WebSocket URI from discovered server
            var host = server.IpAddresses.FirstOrDefault() ?? server.Host;
            _cachedServerUri = new Uri($"ws://{host}:{server.Port}/sendspin");
            _cachedServerUriExpiry = DateTime.UtcNow.Add(CachedServerTtl);

            _logger.Log(discoveryLevel, "Found server: {ServerName} at {Uri}", server.Name, _cachedServerUri);
            return _cachedServerUri;
        }
        finally
        {
            _discoveryLock.Release();
        }
    }

    private static readonly TimeSpan HandshakeRetryInterval = TimeSpan.FromMinutes(1);

    internal static bool ShouldRetryHandshakeSlowly(HandshakeFailureKind kind, CancellationToken ct) =>
        !ct.IsCancellationRequested && kind is (HandshakeFailureKind.LegacyServer
            or HandshakeFailureKind.ServerError or HandshakeFailureKind.HandshakeRejected);

    private async Task<bool> TryHandshakeAsync(PlayerContext context, Uri server, CancellationToken ct)
    {
        try
        {
            await context.Client.ConnectAsync(server, ct);
            ct.ThrowIfCancellationRequested();
            if (context.IncompatibleServer)
            {
                RemoveFromReconnectionQueue(context.Config.Name);
                context.IncompatibleServer = false;
                context.ErrorMessage = null;
            }
            return true;
        }
        catch (SendspinHandshakeException ex) when (ShouldRetryHandshakeSlowly(ex.Kind, ct))
        {
            var name = context.Config.Name;
            if (context.IncompatibleServer)
                return false; // Already scheduled by the retry loop.

            context.IncompatibleServer = true;
            context.DisconnectedAt = null;
            context.ErrorMessage = "Sendspin handshake failed. Requires Music Assistant 2.10.7 or later " +
                "(aiosendspin 10.0.0+). Retrying automatically every minute.";
            context.State = Models.PlayerState.Error;
            var config = _config.GetPlayer(name) ?? new PlayerConfiguration { Name = name };
            var retry = new ReconnectionState(config, NextRetryTime: DateTime.UtcNow + HandshakeRetryInterval,
                HandshakePlayer: context);
            _pendingReconnections[name] = retry;
            if (ct.IsCancellationRequested)
            {
                _pendingReconnections.TryRemove(new(name, retry));
                return false;
            }
            _logger.LogWarning("Player '{Name}': {Error} ({Kind})", name, context.ErrorMessage, ex.Kind);
            _ = BroadcastStatusAsync();
            return false;
        }
    }

    private async Task ConnectPlayerAsync(string name, PlayerContext context, CancellationToken ct)
    {
        try
        {
            if (!context.IncompatibleServer)
            {
                context.State = Models.PlayerState.Starting;
                _ = BroadcastStatusAsync();
            }

            // Discover server if URL not provided
            Uri? serverUri = null;
            if (!string.IsNullOrEmpty(context.Config.ServerUrl))
            {
                serverUri = new Uri(context.Config.ServerUrl);
            }
            else
            {
                // Use cached discovery to avoid race conditions when creating multiple players
                serverUri = await GetOrDiscoverServerAsync(ct);
            }

            // Connect
            if (!context.IncompatibleServer)
            {
                context.State = Models.PlayerState.Connecting;
                _ = BroadcastStatusAsync();
            }

            if (!await TryHandshakeAsync(context, serverUri!, ct))
                return;

            context.State = Models.PlayerState.Connected;
            context.ConnectedAt = DateTime.UtcNow;

            // Capture server info (one-time, not in audio hot path)
            context.ConnectedAddress = $"{serverUri!.Host}:{serverUri.Port}";
            context.ServerName = context.Client.ServerName;

            _ = BroadcastStatusAsync();

            _logger.LogInformation("Player '{Name}' connected to server '{ServerName}' at {Address}",
                name, context.ServerName ?? "unknown", context.ConnectedAddress);

            // Push our configured volume to the server (overrides SDK's default volume:100)
            await PushVolumeToServerAsync(name, context);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Player '{Name}' connection cancelled", name);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || context.IncompatibleServer)
                return;

            if (ex is TimeoutException or InvalidOperationException)
            {
                _logger.LogWarning("Player '{Name}' could not find server: {Message}", name, ex.Message);
            }
            else
            {
                _logger.LogWarning("Player '{Name}' failed to connect: {Message}", name, ex.Message);
            }
            _logger.LogDebug(ex, "Player '{Name}' connection failure details", name);

            context.State = Models.PlayerState.Error;
            context.ErrorMessage = ex.Message;
            _ = BroadcastStatusAsync();

            // If this is an initial connection failure (not managed by TryReconnectPlayerAsync),
            // queue for reconnection so the player doesn't stay in Error state forever.
            // TryReconnectPlayerAsync has its own re-queuing logic, so skip if already pending.
            if (!_pendingReconnections.ContainsKey(name))
            {
                var persistedConfig = _config.Players.TryGetValue(name, out var cfg) ? cfg : null;
                if (persistedConfig != null)
                {
                    // Players without a configured server URL rely on mDNS discovery —
                    // any failure should wait passively for mDNS rather than active retries
                    var isMdnsFailure = string.IsNullOrEmpty(persistedConfig.Server);

                    if (isMdnsFailure)
                    {
                        _logger.LogInformation(
                            "Player '{Name}' waiting for server discovery via mDNS", name);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "Player '{Name}' initial connection failed, queuing for reconnection", name);
                    }

                    await RemoveAndDisposePlayerAsync(name);
                    QueueForReconnection(persistedConfig, mdnsOnly: isMdnsFailure);
                }
            }
        }
    }

    /// <summary>
    /// Wires all event handlers for a player context.
    /// </summary>
    /// <remarks>
    /// Creates and subscribes 5 event handlers:
    /// <list type="bullet">
    /// <item>ConnectionState - tracks connection state and triggers reconnection</item>
    /// <item>PipelineState - tracks playback state (Playing/Buffering/Idle)</item>
    /// <item>PipelineError - handles pipeline errors with auto-stop</item>
    /// <item>PlayerError - handles audio errors with auto-stop</item>
    /// <item>GroupState - logs group average volume (display only, SDK 5.4.0)</item>
    /// <item>PlayerState - handles server volume/mute commands with grace period (SDK 5.4.0)</item>
    /// </list>
    /// </remarks>
    private void WireEvents(string name, PlayerContext context)
    {
        // Create handler references for proper cleanup (prevents memory leaks)
        context.ConnectionStateHandler = CreateConnectionStateHandler(name, context);
        context.PipelineStateHandler = CreatePipelineStateHandler(name, context);
        context.PipelineErrorHandler = CreatePipelineErrorHandler(name, context);
        context.PlayerErrorHandler = CreatePlayerErrorHandler(name, context);
        context.GroupStateHandler = CreateGroupStateHandler(name, context);
        // SDK 5.4.0: PlayerStateChanged for individual player volume/mute commands
        context.PlayerStateHandler = CreatePlayerStateHandler(name, context);
        // SDK 7.2.1: ArtworkCleared for clearing stale album art
        context.ArtworkClearedHandler = CreateArtworkClearedHandler(name, context);

        // Subscribe to events
        context.Client.ConnectionStateChanged += context.ConnectionStateHandler;
        context.Pipeline.StateChanged += context.PipelineStateHandler;
        context.Pipeline.ErrorOccurred += context.PipelineErrorHandler;
        context.Player.ErrorOccurred += context.PlayerErrorHandler;
        context.Client.GroupStateChanged += context.GroupStateHandler;
        // SDK 5.4.0: Subscribe to PlayerStateChanged
        context.Client.PlayerStateChanged += context.PlayerStateHandler;
        // SDK 7.2.1: Subscribe to ArtworkCleared
        context.Client.ArtworkCleared += context.ArtworkClearedHandler;
    }

    /// <summary>
    /// Creates handler for connection state changes (Connected/Disconnected).
    /// Manages state transitions, grace period initialization, and reconnection queueing.
    /// </summary>
    private EventHandler<ConnectionStateChangedEventArgs> CreateConnectionStateHandler(
        string name, PlayerContext context)
    {
        return (_, args) =>
        {
            _logger.LogDebug("Player '{Name}' connection state: {State}", name, args.NewState);

            if (context.IncompatibleServer)
                return;

            var previousState = context.State;

            context.State = args.NewState switch
            {
                ConnectionState.Connected => Models.PlayerState.Connected,
                ConnectionState.Connecting => Models.PlayerState.Connecting,
                ConnectionState.Handshaking => Models.PlayerState.Connecting,
                ConnectionState.Reconnecting => Models.PlayerState.Reconnecting,
                ConnectionState.Disconnected => Models.PlayerState.Stopped,
                ConnectionState.Disconnecting => context.State, // Brief transition, keep current
                _ => context.State
            };

            // Record connection time and push startup volume to server when connected
            // This ensures MA shows the correct startup volume immediately
            if (args.NewState == ConnectionState.Connected)
            {
                context.ConnectedAt = DateTime.UtcNow;
                context.DisconnectedAt = null;  // Clear lightweight reconnect state
                _logger.LogInformation("VOLUME [GracePeriod] Player '{Name}': grace period started for {Duration}s",
                    name, VolumeGracePeriod.TotalSeconds);
                _ = PushVolumeToServerAsync(name, context);
            }

            // Handle disconnection - attempt lightweight reconnect first, fall back to full teardown
            if (args.NewState == ConnectionState.Disconnected &&
                context.ConnectedAt != null &&
                previousState != Models.PlayerState.Stopped &&  // Not user-stopped
                previousState != Models.PlayerState.Error &&    // Not already errored
                !_pendingReconnections.ContainsKey(name) &&     // Not already pending server reconnection
                !_devicePendingPlayers.ContainsKey(name))       // Not waiting for device reconnection
            {
                // Get the persisted configuration for reconnection
                var persistedConfig = _config.Players.TryGetValue(name, out var cfg) ? cfg : null;
                if (persistedConfig == null)
                {
                    _logger.LogWarning("Player '{Name}' has no persisted configuration, cannot auto-reconnect", name);
                    return;
                }

                // First disconnect in this window? Start lightweight reconnect
                if (context.DisconnectedAt == null)
                {
                    context.DisconnectedAt = DateTime.UtcNow;
                    context.State = Models.PlayerState.Reconnecting;
                    context.ErrorMessage = "Reconnecting...";

                    _logger.LogInformation(
                        "Player '{Name}' disconnected, attempting lightweight reconnect (60s window, audio continues from buffer)",
                        name);

                    FireAndForget(async () =>
                    {
                        await AttemptLightweightReconnectAsync(name, context, persistedConfig);
                    }, $"Lightweight reconnect for '{name}'", _logger);
                }
                else
                {
                    // This fires if the lightweight reconnect itself disconnected again
                    // (e.g., handshake timeout). AttemptLightweightReconnectAsync's retry loop handles this.
                    _logger.LogDebug("Player '{Name}' disconnected during lightweight reconnect window, retry loop will handle", name);
                }
            }

            // Broadcast status update on connection state change
            _ = BroadcastStatusAsync();
        };
    }

    /// <summary>
    /// Creates handler for pipeline state changes (Playing/Buffering/Idle).
    /// Updates player state and pushes volume on playback start.
    /// </summary>
    private EventHandler<AudioPipelineState> CreatePipelineStateHandler(
        string name, PlayerContext context)
    {
        return (_, state) =>
        {
            _logger.LogDebug("Player '{Name}' pipeline state: {State}", name, state);

            var previousState = context.State;

            var stateStr = state.ToString();

            if (state == AudioPipelineState.Playing)
            {
                context.State = Models.PlayerState.Playing;

                // Refresh cached device info now that PulseAudio has negotiated the actual
                // hardware format. On first play after cold start, the sink may switch from
                // its default rate (e.g. 44100Hz) to the stream's rate (e.g. 48000Hz).
                // Without this refresh, stats would show the stale pre-negotiation rate.
                // Run async because GetDevice() spawns pactl which shouldn't block the callback.
                if (!string.IsNullOrEmpty(context.Config.DeviceId))
                {
                    var deviceId = context.Config.DeviceId;
                    var oldRate = context.CachedDevice?.DefaultSampleRate;
                    FireAndForget(async () =>
                    {
                        await Task.Yield();
                        var refreshedDevice = _backendFactory.GetDevice(deviceId);
                        if (refreshedDevice != null)
                        {
                            context.CachedDevice = refreshedDevice;
                            if (oldRate != refreshedDevice.DefaultSampleRate)
                            {
                                _logger.LogInformation(
                                    "Player '{Name}' hardware rate updated: {OldRate}Hz -> {NewRate}Hz",
                                    name, oldRate, refreshedDevice.DefaultSampleRate);
                            }
                        }
                    }, $"Refresh device info for '{name}'", _logger);
                }
            }
            else if (state == AudioPipelineState.Buffering)
                context.State = Models.PlayerState.Buffering;
            else if (state == AudioPipelineState.Idle)
                context.State = Models.PlayerState.Connected;
            else if (stateStr is "Starting")
            {
                context.State = Models.PlayerState.Starting;
                _logger.LogInformation("Player '{Name}' pipeline is starting", name);
            }
            else if (stateStr is "Stopping")
            {
                context.State = Models.PlayerState.Connected;
                _logger.LogInformation("Player '{Name}' pipeline is stopping", name);
            }
            else if (stateStr is "Dropping" or "Disconnecting")
                _logger.LogInformation("Player '{Name}' pipeline state: {State}", name, stateStr);
            else if (stateStr is "Inserting")
                _logger.LogWarning("Player '{Name}' pipeline is inserting frames (possible sync issue)", name);
            else
            {
                // Truly unknown state — log as warning so we notice SDK changes
                _logger.LogWarning("Player '{Name}' received unknown pipeline state: {State}", name, stateStr);
            }

            // Notify trigger service of playback state changes
            // Activate when transitioning TO an active state (Playing/Buffering) from inactive
            // Deactivate when transitioning TO a stopped state (Idle/Stopping) from active
            var isActiveState = state == AudioPipelineState.Playing || state == AudioPipelineState.Buffering;
            var wasInactiveState = previousState != Models.PlayerState.Playing && previousState != Models.PlayerState.Buffering;
            var isStoppedState = state == AudioPipelineState.Idle || stateStr is "Stopping";
            var wasActiveState = previousState == Models.PlayerState.Playing || previousState == Models.PlayerState.Buffering;

            if (isActiveState && wasInactiveState)
            {
                _triggerService.OnPlayerStarted(name, context.Config.DeviceId);
            }
            else if (isStoppedState && wasActiveState)
            {
                _triggerService.OnPlayerStopped(name, context.Config.DeviceId);
            }

            // Broadcast status update on pipeline state change
            _ = BroadcastStatusAsync();
        };
    }

    /// <summary>
    /// Creates handler for pipeline errors (decoder failures, etc.).
    /// Detects device loss errors and queues for device reconnection if possible.
    /// </summary>
    private EventHandler<AudioPipelineError> CreatePipelineErrorHandler(
        string name, PlayerContext context)
    {
        return (_, error) =>
        {
            _logger.LogError(error.Exception, "Player '{Name}' pipeline error: {Message}",
                name, error.Message);
            context.ErrorMessage = error.Message;

            // Check if this is a device loss error (USB unplug with DontMove flag)
            var isDeviceLoss = error.Message.Contains("Audio device lost") ||
                               error.Message.Contains("Entity killed") ||
                               error.Message.Contains("No such entity");

            if (isDeviceLoss && _subscriptionService?.IsReady == true)
            {
                // Start grace period - don't immediately disconnect from MA
                // USB bus glitches can briefly kill streams on other devices on the same controller
                StartDeviceLossGracePeriod(name, context, "pipeline");
            }
            else
            {
                // Auto-stop player on pipeline error to prevent resource waste
                // Also falls back here if subscription service isn't ready (PA failed)
                _logger.LogWarning("Auto-stopping player '{Name}' due to pipeline error", name);
                FireAndForget(
                    StopPlayerInternalAsync(name, "Pipeline error: " + error.Message),
                    $"StopPlayerInternalAsync for '{name}' (pipeline error)", _logger);
            }
        };
    }

    /// <summary>
    /// Creates handler for audio player errors (device unavailable, etc.).
    /// Detects device loss errors and queues for device reconnection if possible.
    /// </summary>
    private EventHandler<AudioPlayerError> CreatePlayerErrorHandler(
        string name, PlayerContext context)
    {
        return (_, error) =>
        {
            _logger.LogError(error.Exception, "Player '{Name}' audio error: {Message}",
                name, error.Message);
            context.ErrorMessage = error.Message;

            // Check if this is a device loss error (USB unplug with DontMove flag)
            var isDeviceLoss = error.Message.Contains("Audio device lost") ||
                               error.Message.Contains("No such entity");

            if (isDeviceLoss && _subscriptionService?.IsReady == true)
            {
                // Start grace period - don't immediately disconnect from MA
                // USB bus glitches can briefly kill streams on other devices on the same controller
                StartDeviceLossGracePeriod(name, context, "audio");
            }
            else
            {
                // Original behavior for non-device errors
                // Also falls back here if subscription service isn't ready (PA failed)
                _logger.LogWarning("Auto-stopping player '{Name}' due to audio error", name);
                FireAndForget(
                    StopPlayerInternalAsync(name, "Audio error: " + error.Message),
                    $"StopPlayerInternalAsync for '{name}' (audio error)", _logger);
            }
        };
    }

    #region Device Auto-Reconnection

    /// <summary>
    /// Starts a grace period before reacting to device loss.
    /// USB bus glitches can briefly kill streams on devices sharing the same controller.
    /// By waiting briefly, we can often recover the stream without disconnecting from MA.
    /// </summary>
    private void StartDeviceLossGracePeriod(string name, PlayerContext context, string source)
    {
        // A short on-delay can expire before the device-loss grace period ends.
        _triggerService.OnPlayerStopped(name, context.Config.DeviceId, pendingOnly: true);

        // Cancel any existing grace period for this player (debounce multiple errors)
        if (_deviceLossGracePeriods.TryRemove(name, out var existingCts))
        {
            existingCts.Cancel();
            // Don't dispose here - the old task's finally block will handle it
            // Disposing now causes ObjectDisposedException in the old task
        }

        var cts = new CancellationTokenSource();
        _deviceLossGracePeriods[name] = cts;

        _logger.LogWarning(
            "Player '{Name}' detected device loss ({Source}), starting {Ms}ms grace period before disconnect",
            name, source, DeviceLossGracePeriodMs);

        // Immediately update UI to show device issue (don't wait for grace period)
        // Note: Don't change state yet - keep player in current state so recovery can work
        // The error message will indicate the issue to the user
        context.ErrorMessage = "Audio device disconnected, checking...";
        _ = BroadcastStatusAsync();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DeviceLossGracePeriodMs, cts.Token);
                await HandleDeviceLossAfterGracePeriodAsync(name, context);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Grace period cancelled for '{Name}'", name);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Grace period handler failed for '{Name}', falling back to reconnection queue", name);
                // Don't leave the player stuck - queue for reconnection as fallback
                try
                {
                    await QueueForDeviceReconnectionAsync(name, context);
                }
                catch (Exception innerEx)
                {
                    _logger.LogError(innerEx, "Failed to queue '{Name}' for reconnection after grace period failure", name);
                }
            }
            finally
            {
                // Only remove from dictionary if we're still the active grace period
                // (avoids removing a newer grace period that superseded us)
                _deviceLossGracePeriods.TryRemove(KeyValuePair.Create(name, cts));
                cts.Dispose();
            }
        });
    }

    /// <summary>
    /// Handles device loss after grace period expires.
    /// If the sink is still available, attempts stream recovery without disconnecting from MA.
    /// If the sink is gone, falls back to full disconnect/reconnect.
    /// </summary>
    private async Task HandleDeviceLossAfterGracePeriodAsync(string name, PlayerContext context)
    {
        // Check if player was already stopped/removed during grace period
        if (!_players.ContainsKey(name))
        {
            _logger.LogDebug("Player '{Name}' no longer exists after grace period", name);
            return;
        }

        // Check if sink is still available
        var sinkName = context.Config.DeviceId;
        var device = !string.IsNullOrEmpty(sinkName) ? _backendFactory.GetDevice(sinkName) : null;

        if (device != null)
        {
            // Sink still exists! Try to recreate just the PA stream (no MA disconnect)
            _logger.LogInformation(
                "Player '{Name}' sink still available after grace period, attempting stream recovery",
                name);

            try
            {
                await RecoverPlayerStreamAsync(name, context);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stream recovery failed for '{Name}', falling back to full reconnect", name);
            }
        }

        // Sink gone or recovery failed - queue for reconnection
        _logger.LogWarning("Player '{Name}' sink unavailable after grace period, queuing for reconnection", name);
        await QueueForDeviceReconnectionAsync(name, context);
    }

    /// <summary>
    /// Attempts to recover a player's audio stream by recreating it on the same device.
    /// This preserves the MA connection and group membership.
    /// </summary>
    private async Task RecoverPlayerStreamAsync(string name, PlayerContext context)
    {
        // Check if player is still in a recoverable state
        // If already stopped or queued for reconnection, skip recovery
        if (context.State == Models.PlayerState.Stopped ||
            context.State == Models.PlayerState.Error ||
            _devicePendingPlayers.ContainsKey(name))
        {
            _logger.LogDebug("Player '{Name}' already stopped or queued, skipping stream recovery", name);
            return;
        }

        var deviceId = context.Config.DeviceId;

        _logger.LogInformation("Attempting stream recovery for '{Name}' on device '{Device}'", name, deviceId);

        // Use SwitchDeviceAsync to switch to the SAME device
        // This recreates the PA stream without disconnecting from MA
        await context.Pipeline.SwitchDeviceAsync(deviceId, CancellationToken.None);

        if (context.State is Models.PlayerState.Playing or Models.PlayerState.Buffering)
            _triggerService.OnPlayerStarted(name, deviceId);

        context.ErrorMessage = null;
        _logger.LogInformation("Player '{Name}' stream recovered successfully, MA connection preserved", name);

        _ = BroadcastStatusAsync();
    }

    /// <summary>
    /// Queues a player for automatic restart when its audio device reappears.
    /// Called when a player loses its audio device (USB unplug).
    /// </summary>
    private async Task QueueForDeviceReconnectionAsync(string name, PlayerContext context)
    {
        // Guard against double-handling (both pipeline and player error handlers may fire)
        if (_devicePendingPlayers.ContainsKey(name))
        {
            _logger.LogDebug("Player '{Name}' already queued for device reconnection, skipping duplicate", name);
            return;
        }

        // Get persisted config for later restart
        var persistedConfig = _config.Players.TryGetValue(name, out var cfg) ? cfg : null;
        if (persistedConfig == null)
        {
            _logger.LogWarning("Player '{Name}' has no persisted config, cannot auto-restart on device reconnection", name);
            await StopPlayerInternalAsync(name, "Device lost (no config for reconnect)");
            return;
        }

        // Get device configuration with identifiers for robust matching
        // IMPORTANT: Get fresh identifiers from the backend (not saved config) because
        // devices.yaml may not exist or may not have this device saved.
        DeviceConfiguration? deviceConfig = null;
        if (!string.IsNullOrEmpty(context.Config.DeviceId))
        {
            var currentDevice = _backendFactory.GetDevice(context.Config.DeviceId);
            if (currentDevice?.Identifiers != null)
            {
                // Create a DeviceConfiguration with fresh identifiers from the live device
                deviceConfig = new DeviceConfiguration
                {
                    LastKnownSinkName = currentDevice.Id,
                    Identifiers = DeviceIdentifiersConfig.FromModel(currentDevice.Identifiers)
                };
            }
            else
            {
                // Fallback to saved config if device already gone or has no identifiers
                deviceConfig = _config.GetDeviceConfigBySinkName(context.Config.DeviceId);
            }
        }

        // Check if player was playing before device loss (capture before we set state to Stopped)
        var wasPlaying = context.State == Models.PlayerState.Playing ||
                         context.State == Models.PlayerState.Buffering;

        // IMPORTANT: Add to device-pending queue FIRST, before any operations that might
        // trigger other handlers. This prevents the connection state handler from
        // queueing for server reconnection.
        _devicePendingPlayers[name] = new DevicePendingState(
            persistedConfig,
            deviceConfig,
            DateTime.UtcNow,
            wasPlaying);

        _logger.LogInformation(
            "Player '{Name}' queued for device reconnection. Device: {Device}, WasPlaying: {WasPlaying}, Identifiers: Serial={Serial}, BusPath={BusPath}",
            name,
            context.Config.DeviceId ?? "(default)",
            wasPlaying,
            deviceConfig?.Identifiers?.Serial ?? "(none)",
            deviceConfig?.Identifiers?.BusPath ?? "(none)");

        // Update player state for UI - show as Stopped with error message
        // (not Reconnecting - we're waiting for the physical device, not the server)
        context.State = Models.PlayerState.Stopped;
        context.ErrorMessage = "Audio device disconnected. Will auto-restart when device is reconnected.";

        // Stop the player properly
        try
        {
            await context.Pipeline.StopAsync().WaitAsync(DisposalTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error stopping pipeline for '{Name}' after device loss", name);
        }

        try
        {
            await context.Client.DisconnectAsync("restart").WaitAsync(DisposalTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error disconnecting client for '{Name}' after device loss", name);
        }

        _ = BroadcastStatusAsync();
    }

    /// <summary>
    /// Called when PulseAudio reports a new sink appeared (e.g., USB device plugged in).
    /// Triggers check for device-pending players after a short delay and notifies UI.
    /// </summary>
    private void OnSinkAppeared(object? sender, SinkEventArgs args)
    {
        _logger.LogDebug("Sink appeared (index={Index}), notifying UI and checking {Count} device-pending players",
            args.Index, _devicePendingPlayers.Count);

        // Small delay to let PulseAudio fully register the new sink
        Task.Run(async () =>
        {
            await Task.Delay(500);

            // Notify UI that device list has changed
            await _hubContext.BroadcastDeviceListChangedAsync();

            // Check if any pending players can now be restarted
            // Use blocking wait to serialize sink events (don't drop events)
            // The TryRemove check in CheckDevicePendingPlayersAsync prevents duplicate restarts
            if (!_devicePendingPlayers.IsEmpty)
            {
                await _sinkEventLock.WaitAsync();
                try
                {
                    await CheckDevicePendingPlayersAsync();
                }
                finally
                {
                    _sinkEventLock.Release();
                }
            }
        });
    }

    /// <summary>
    /// Called when PulseAudio reports a sink disappeared (e.g., USB device unplugged).
    /// Notifies UI and checks if any active players lost their device.
    /// </summary>
    private void OnSinkDisappeared(object? sender, SinkEventArgs args)
    {
        _logger.LogDebug("Sink disappeared (index={Index}), notifying UI and checking players", args.Index);

        Task.Run(async () =>
        {
            // Notify UI that device list has changed
            await _hubContext.BroadcastDeviceListChangedAsync();

            // Check if any active players were using a sink that no longer exists
            // Use blocking wait to serialize sink events (don't drop events)
            await _sinkEventLock.WaitAsync();
            try
            {
                await CheckPlayersForLostDeviceAsync();
            }
            finally
            {
                _sinkEventLock.Release();
            }
        });
    }

    /// <summary>
    /// Checks all active players to see if their device has disappeared.
    /// Triggers device loss handling for any players whose sink no longer exists.
    /// This handles the case where a device is unplugged while the player is idle (not streaming).
    /// </summary>
    private async Task CheckPlayersForLostDeviceAsync()
    {
        // Small delay to let PulseAudio fully process the sink removal
        await Task.Delay(200);

        foreach (var (name, context) in _players.ToArray())
        {
            if (_disposed)
                break;

            // Skip players already in error/stopped state or already pending device reconnection
            if (context.State == Models.PlayerState.Error ||
                context.State == Models.PlayerState.Stopped ||
                _devicePendingPlayers.ContainsKey(name) ||
                _deviceLossGracePeriods.ContainsKey(name))
            {
                continue;
            }

            var deviceId = context.Config.DeviceId;
            if (string.IsNullOrEmpty(deviceId))
                continue;

            // Check if the player's device still exists
            if (!_backendFactory.ValidateDevice(deviceId, out _))
            {
                _logger.LogWarning(
                    "Player '{Name}' device '{Device}' no longer available (detected via sink disappear event)",
                    name, deviceId);

                // Start the grace period - this handles debouncing and recovery attempts
                StartDeviceLossGracePeriod(name, context, "sink-disappear");
            }
        }
    }

    /// <summary>
    /// Checks all device-pending players to see if their device has reappeared.
    /// Uses DeviceMatchingService for robust matching by serial/bus path.
    /// </summary>
    private async Task CheckDevicePendingPlayersAsync()
    {
        foreach (var (name, state) in _devicePendingPlayers.ToArray())
        {
            if (_disposed)
                break;

            try
            {
                string? newSinkName = null;

                if (state.DeviceConfig?.Identifiers != null)
                {
                    // Use DeviceMatchingService for robust matching by serial/bus path
                    var deviceMatching = new DeviceMatchingService(
                        _loggerFactory.CreateLogger<DeviceMatchingService>(),
                        _config,
                        _backendFactory,
                        null!, // customSinks not needed for matching
                        null!  // alsaCapabilities not needed for matching
                    );

                    newSinkName = deviceMatching.FindCurrentSinkName(state.DeviceConfig);
                }
                else if (!string.IsNullOrEmpty(state.Config.Device))
                {
                    // No device config with identifiers - try exact sink name match
                    var device = _backendFactory.GetDevice(state.Config.Device);
                    if (device != null)
                        newSinkName = device.Id;
                }

                if (newSinkName != null)
                {
                    // Remove from pending queue atomically - only proceed if WE removed it
                    // This prevents race conditions where multiple sink events trigger
                    // concurrent restart attempts for the same player
                    if (!_devicePendingPlayers.TryRemove(name, out _))
                    {
                        _logger.LogDebug(
                            "Player '{Name}' already being restarted by another task, skipping",
                            name);
                        continue;
                    }

                    _logger.LogInformation(
                        "Device reappeared for player '{Name}': {SinkName}. Restarting player.",
                        name, newSinkName);

                    // Update config if sink name changed
                    if (state.Config.Device != newSinkName)
                    {
                        _config.UpdatePlayerField(name, cfg => cfg.Device = newSinkName, save: true);
                    }

                    // Restart the player
                    await RestartPlayerAfterDeviceReconnectAsync(name, state.Config, newSinkName, state.WasPlaying);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error checking device-pending player '{Name}'", name);
            }
        }
    }

    /// <summary>
    /// Restarts a player after its audio device has reappeared.
    /// </summary>
    /// <param name="name">Player name.</param>
    /// <param name="config">Player configuration.</param>
    /// <param name="newSinkName">The sink name of the reconnected device.</param>
    /// <param name="wasPlaying">Whether the player was playing before device loss.</param>
    private async Task RestartPlayerAfterDeviceReconnectAsync(
        string name,
        PlayerConfiguration config,
        string newSinkName,
        bool wasPlaying)
    {
        try
        {
            // First, fully remove and dispose the existing player context
            await RemoveAndDisposePlayerAsync(name);

            // Create fresh player with the (possibly updated) device
            var request = new PlayerCreateRequest
            {
                Name = config.Name,
                Device = newSinkName,
                ClientId = ClientIdGenerator.Generate(config.Name),
                ServerUrl = config.Server,
                Volume = config.Volume ?? 100,
                DelayMs = config.OutputDelayMs ?? 0,
                AdvertisedFormat = config.AdvertisedFormat,
                Persist = false // Already persisted
            };

            await CreatePlayerAsync(request, CancellationToken.None);

            _logger.LogInformation("Player '{Name}' restarted after device reconnection", name);

            // Resume playback if was playing before device loss AND auto-resume is enabled
            var autoResume = config.AutoResume;
            if (wasPlaying && autoResume)
            {
                // Small delay to ensure player is fully connected before sending command
                await Task.Delay(500);

                if (_players.TryGetValue(name, out var newContext) && newContext.Client != null)
                {
                    try
                    {
                        _logger.LogInformation("Player '{Name}' was playing before device loss, sending play command (auto-resume enabled)", name);
                        await newContext.Client.SendCommandAsync("play");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to send play command to resume playback for '{Name}'", name);
                    }
                }
            }
            else if (wasPlaying && !autoResume)
            {
                _logger.LogInformation("Player '{Name}' was playing before device loss but auto-resume is disabled, not resuming", name);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restart player '{Name}' after device reconnection", name);

            // Re-queue for device reconnection on failure (preserve WasPlaying state)
            var persistedConfig = _config.Players.TryGetValue(name, out var cfg) ? cfg : null;
            if (persistedConfig != null)
            {
                _devicePendingPlayers[name] = new DevicePendingState(
                    persistedConfig,
                    null, // Device config may be stale
                    DateTime.UtcNow,
                    wasPlaying);
            }
        }
    }

    #endregion

    /// <summary>
    /// Handles GroupState events from the SDK.
    /// GroupState contains group-level data (average volume, muted, metadata).
    /// This is for logging/diagnostics — individual player commands come via PlayerStateChanged.
    /// </summary>
    private EventHandler<GroupState> CreateGroupStateHandler(
        string name, PlayerContext context)
    {
        return (_, group) =>
        {
            _logger.LogDebug(
                "GROUPSTATE Player '{Name}': GroupId={GroupId} vol={GroupVol}% muted={GroupMuted} (local vol={LocalVol}%)",
                name, group.GroupId, group.Volume, group.Muted, context.Config.Volume);
        };
    }

    /// <summary>
    /// Creates handler for server player-specific volume/mute commands (from Music Assistant UI, etc.).
    /// This handler receives commands directed at this specific player, not group averages.
    /// Implements grace period logic to preserve startup volume for 5 seconds after connection.
    /// </summary>
    /// <remarks>
    /// SDK 5.4.0 change: PlayerStateChanged is for individual player commands.
    /// GroupStateChanged now represents the average volume displayed to controllers.
    /// SDK automatically acknowledges by sending client/state when applying commands.
    /// </remarks>
    private EventHandler<SdkPlayerState> CreatePlayerStateHandler(
        string name, PlayerContext context)
    {
        return (_, playerState) =>
        {
            // Prevent feedback loops when we initiated the change
            if (context.IsUpdatingFromServer)
            {
                _logger.LogDebug(
                    "PLAYERSTATE Player '{Name}': ignoring echo (IsUpdatingFromServer=true)",
                    name);
                return;
            }

            _logger.LogInformation(
                "PLAYERSTATE Player '{Name}': received vol={ServerVol}% muted={ServerMuted} (local vol={LocalVol}% muted={LocalMuted})",
                name, playerState.Volume, playerState.Muted, context.Config.Volume, context.Player.IsMuted);

            // Clamp volume to valid range
            var serverVolume = Math.Clamp(playerState.Volume, 0, 100);

            // Check if we're within the grace period after connection
            var isWithinGracePeriod = context.ConnectedAt.HasValue &&
                                     (DateTime.UtcNow - context.ConnectedAt.Value) < VolumeGracePeriod;

            // Handle volume changes
            if (serverVolume != context.Config.Volume)
            {
                if (isWithinGracePeriod)
                {
                    var gracePeriodRemaining = VolumeGracePeriod - (DateTime.UtcNow - context.ConnectedAt!.Value);
                    _logger.LogInformation(
                        "VOLUME [GracePeriod] Player '{Name}': ignoring MA volume {NewVol}% (within grace period, keeping startup volume {OldVol}%, {Remaining:F1}s remaining)",
                        name, serverVolume, context.Config.Volume, gracePeriodRemaining.TotalSeconds);

                    // The SDK has already applied MA's level to the pipeline before raising this
                    // event, so undo it or the output would disagree with the volume we keep.
                    context.Pipeline.SetVolume(context.Config.Volume);

                    // Push our startup volume back to MA aggressively
                    FireAndForget(async () =>
                    {
                        try
                        {
                            context.IsUpdatingFromServer = true;
                            await context.Client.SetVolumeAsync(context.Config.Volume);
                            _logger.LogInformation("VOLUME [GracePeriod] Player '{Name}': pushed startup volume {Volume}% back to MA",
                                name, context.Config.Volume);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to push startup volume for '{Name}'", name);
                        }
                        finally
                        {
                            context.IsUpdatingFromServer = false;
                        }
                    }, $"Grace period volume push for '{name}'", _logger);

                    return; // Don't update local volume or broadcast
                }

                // Outside grace period - accept MA's volume updates normally
                _logger.LogInformation("VOLUME [ServerSync] Player '{Name}': {OldVol}% -> {NewVol}%",
                    name, context.Config.Volume, serverVolume);

                // Update runtime config
                context.Config.Volume = serverVolume;

                // Apply volume locally - player is authoritative for its own volume
                context.Pipeline.SetVolume(serverVolume);

                // Note: SDK 5.4.0 auto-acknowledges by sending client/state,
                // so we don't need to call SendPlayerStateAsync manually

                // Broadcast to UI so slider updates
                _ = BroadcastStatusAsync();

                // Persist volume to config so it survives restarts
                _config.UpdatePlayerField(name, cfg => cfg.Volume = serverVolume, save: true);
            }

            // Handle mute state from server
            if (playerState.Muted != context.Player.IsMuted)
            {
                // Check if within mute change grace period (500ms)
                // This prevents MA's stale response from overriding our recent mute change
                var muteGracePeriod = TimeSpan.FromMilliseconds(500);
                var isWithinMuteGrace = context.LastMuteChangeAt.HasValue &&
                    (DateTime.UtcNow - context.LastMuteChangeAt.Value) < muteGracePeriod;

                if (isWithinMuteGrace && playerState.Muted != context.LastConfirmedMuted)
                {
                    _logger.LogDebug(
                        "MUTE [ServerSync] Player '{Name}': ignoring server mute={ServerMuted} " +
                        "(within grace period, last confirmed={LastConfirmed})",
                        name, playerState.Muted, context.LastConfirmedMuted);
                    return;
                }

                _logger.LogInformation("MUTE [ServerSync] Player '{Name}': {OldState} -> {NewState}",
                    name,
                    context.Player.IsMuted ? "muted" : "unmuted",
                    playerState.Muted ? "muted" : "unmuted");

                // Update local state
                context.Pipeline.SetMuted(playerState.Muted);
                context.Player.IsMuted = playerState.Muted;
                context.LastConfirmedMuted = playerState.Muted;

                _ = BroadcastStatusAsync();
            }
        };
    }

    /// <summary>
    /// Creates handler for server-cleared artwork.
    /// The SDK already sets artwork URL to null internally;
    /// we just broadcast to UI so stale album art is cleared.
    /// </summary>
    /// <remarks>
    /// SDK 7.2.1 change: ArtworkCleared fires when server sends empty artwork.
    /// </remarks>
    private EventHandler<ArtworkClearedEventArgs> CreateArtworkClearedHandler(
        string name, PlayerContext context)
    {
        return (_, _) =>
        {
            _logger.LogDebug(
                "Player '{Name}': artwork cleared by server",
                name);

            // Broadcast to UI so album art display clears
            _ = BroadcastStatusAsync();
        };
    }

    /// <summary>
    /// Unsubscribes all event handlers from a player context.
    /// Must be called before disposal to prevent memory leaks and access to disposed objects.
    /// </summary>
    private void UnwireEvents(PlayerContext context)
    {
        // Unsubscribe in reverse order of subscription
        // SDK 7.2.1: Unsubscribe ArtworkCleared first (subscribed last)
        if (context.ArtworkClearedHandler != null)
        {
            context.Client.ArtworkCleared -= context.ArtworkClearedHandler;
            context.ArtworkClearedHandler = null;
        }

        // SDK 5.4.0: Unsubscribe PlayerStateChanged
        if (context.PlayerStateHandler != null)
        {
            context.Client.PlayerStateChanged -= context.PlayerStateHandler;
            context.PlayerStateHandler = null;
        }

        if (context.GroupStateHandler != null)
        {
            context.Client.GroupStateChanged -= context.GroupStateHandler;
            context.GroupStateHandler = null;
        }

        if (context.PlayerErrorHandler != null)
        {
            context.Player.ErrorOccurred -= context.PlayerErrorHandler;
            context.PlayerErrorHandler = null;
        }

        if (context.PipelineErrorHandler != null)
        {
            context.Pipeline.ErrorOccurred -= context.PipelineErrorHandler;
            context.PipelineErrorHandler = null;
        }

        if (context.PipelineStateHandler != null)
        {
            context.Pipeline.StateChanged -= context.PipelineStateHandler;
            context.PipelineStateHandler = null;
        }

        if (context.ConnectionStateHandler != null)
        {
            context.Client.ConnectionStateChanged -= context.ConnectionStateHandler;
            context.ConnectionStateHandler = null;
        }
    }

    private PlayerResponse CreateResponse(string name, PlayerContext context)
    {
        var bufferStats = context.Pipeline.BufferStats;

        // Check if player is pending reconnection
        var isPendingReconnection = _pendingReconnections.TryGetValue(name, out var reconnectState);

        // During reconnection, override transitional/error states so the UI doesn't flicker
        var displayState = context.State;
        if (isPendingReconnection && !context.IncompatibleServer && !reconnectState!.WasUserStopped &&
            displayState is Models.PlayerState.Starting or Models.PlayerState.Connecting
                        or Models.PlayerState.Created or Models.PlayerState.Error
                        or Models.PlayerState.Stopped)
        {
            displayState = reconnectState.MdnsOnly
                ? Models.PlayerState.WaitingForServer
                : Models.PlayerState.Reconnecting;
        }

        // Get startup volume from persisted config (not runtime config which changes with MA)
        var startupVolume = _config.Players.TryGetValue(name, out var persistedConfig)
            ? persistedConfig.Volume ?? 100
            : context.Config.Volume;

        return new PlayerResponse(
            Name: name,
            State: displayState,
            Device: context.Config.DeviceId,
            ClientId: context.Config.ClientId,
            ServerUrl: context.Config.ServerUrl,
            ServerName: context.ServerName,
            ConnectedAddress: context.ConnectedAddress,
            Volume: context.Config.Volume, // Runtime volume (synced with MA)
            StartupVolume: startupVolume,   // Startup volume (from persisted config)
            IsMuted: context.Player.IsMuted,
            DelayMs: context.Config.DelayMs,
            OutputLatencyMs: context.Player.OutputLatencyMs,
            CreatedAt: context.CreatedAt,
            ConnectedAt: context.ConnectedAt,
            ErrorMessage: displayState is Models.PlayerState.Reconnecting or Models.PlayerState.WaitingForServer
                ? null : context.ErrorMessage,
            IsClockSynced: context.Client.IsClockSynced,
            Metrics: bufferStats != null ? new PlayerMetrics(
                BufferLevel: (int)bufferStats.BufferedMs,
                BufferCapacity: (int)bufferStats.TargetMs,
                SamplesPlayed: context.SamplesPlayed,
                Underruns: bufferStats.UnderrunCount,
                Overruns: bufferStats.OverrunCount
            ) : null,
            DeviceCapabilities: context.DeviceCapabilities,
            IsPendingReconnection: isPendingReconnection,
            AutoResume: persistedConfig?.AutoResume ?? false,
            ReconnectionAttempts: isPendingReconnection ? reconnectState!.RetryCount : null,
            NextReconnectionAttempt: isPendingReconnection ? reconnectState!.NextRetryTime : null,
            AdvertisedFormat: context.Config.AdvertisedFormat,
            CurrentTrack: GetTrackInfo(context.Client.CurrentGroup?.Metadata),
            PreferredFormatLabel: context.Capabilities.AudioFormats.FirstOrDefault() is { } preferred
                ? AudioFormatCatalog.FormatLabel(preferred) : null,
            ReceivingFormatLabel: displayState is Models.PlayerState.Playing or Models.PlayerState.Buffering &&
                context.Pipeline.CurrentFormat is { } receiving
                ? AudioFormatCatalog.FormatLabel(receiving) : null
        );
    }

    /// <summary>
    /// Converts SDK TrackMetadata to our TrackInfo model.
    /// </summary>
    private static TrackInfo? GetTrackInfo(Sendspin.SDK.Models.TrackMetadata? metadata)
    {
        if (metadata == null || string.IsNullOrEmpty(metadata.Title))
            return null;

        return new TrackInfo(
            Title: metadata.Title,
            Artist: metadata.Artist,
            Album: metadata.Album,
            ArtworkUrl: metadata.ArtworkUrl,
            DurationSeconds: metadata.Duration,
            PositionSeconds: metadata.Position
        );
    }

    /// <summary>
    /// Gets real-time stats for a player (Stats for Nerds).
    /// </summary>
    /// <param name="name">Player name.</param>
    /// <returns>Stats response or null if player not found.</returns>
    public PlayerStatsResponse? GetPlayerStats(string name)
    {
        if (!_players.TryGetValue(name, out var context))
            return null;

        // Use cached device info (captured at player creation)
        // This avoids running pactl every time stats are requested
        return PlayerStatsMapper.BuildStats(
            name,
            context.Pipeline,
            context.ClockSync,
            context.Player,
            context.CachedDevice);
    }

    private static string GenerateClientId(string name)
    {
        // Use the ClientIdGenerator utility for consistent MD5-based IDs
        return ClientIdGenerator.Generate(name);
    }

    /// <summary>
    /// Resolves the capabilities used for a player's advertised formats and stats reporting.
    /// </summary>
    /// <param name="deviceId">Sink name of the player's device, or null for the default device.</param>
    /// <returns>The device's ALSA-probed capabilities, or the backend's own probe when it has none.</returns>
    /// <remarks>
    /// The backend probe is a single fixed hi-res table under PulseAudio, so it must not be the
    /// primary source — only the enriched device carries per-device hardware data. A null device
    /// resolves to the default sink, which has real capabilities of its own.
    /// </remarks>
    private DeviceCapabilities? ResolveDeviceCapabilities(string? deviceId)
    {
        try
        {
            var matching = _serviceProvider.GetService<DeviceMatchingService>();
            if (matching != null)
                return matching.GetFormatCapabilities(deviceId);
        }
        catch (Exception ex)
        {
            // Capability lookup must never block player creation
            _logger.LogDebug(ex, "Could not resolve enriched capabilities for device '{Device}'",
                deviceId ?? "(default)");
        }

        return _backendFactory.GetDeviceCapabilities(deviceId);
    }

    /// <summary>
    /// Builds the format list a player advertises, derived from its DAC and ordered by the player's preference.
    /// </summary>
    /// <param name="playerName">Player name, for logging.</param>
    /// <param name="advertisedFormat">Persisted preference string, or null for the device default.</param>
    /// <param name="capabilities">Probed device capabilities, or null when unavailable.</param>
    /// <returns>The full advertisable list with the preferred entry first.</returns>
    private List<AudioFormat> BuildAdvertisedFormats(
        string playerName,
        string? advertisedFormat,
        DeviceCapabilities? capabilities)
    {
        var allFormats = AudioFormatCatalog.BuildFormats(capabilities);

        var preferred = AudioFormatCatalog.ResolvePreferred(allFormats, advertisedFormat, capabilities);
        if (preferred == null)
        {
            preferred = AudioFormatCatalog.ResolveDefault(allFormats, capabilities);
            _logger.LogWarning(
                "Player '{Name}': device cannot do advertised format '{Format}', falling back to {Fallback}",
                playerName, advertisedFormat, AudioFormatCatalog.ToFormatId(preferred));
        }

        var ordered = AudioFormatCatalog.WithPreferredFirst(allFormats, preferred);

        _logger.LogInformation(
            "Player '{Name}': advertising {Count} formats, preferred {Preferred}",
            playerName, ordered.Count, AudioFormatCatalog.ToFormatId(preferred));

        return ordered;
    }

    /// <summary>
    /// Internal method to stop a player due to an error, preserving it for restart.
    /// Unlike StopPlayerAsync, this keeps the player in the dictionary so it can be restarted.
    /// </summary>
    /// <param name="name">The player name.</param>
    /// <param name="reason">The reason for stopping (error message).</param>
    private async Task StopPlayerInternalAsync(string name, string reason)
    {
        // Cancel any pending device loss grace period for this player
        if (_deviceLossGracePeriods.TryRemove(name, out var graceCts))
        {
            graceCts.Cancel();
            graceCts.Dispose();
        }

        if (!_players.TryGetValue(name, out var context))
            return;

        // Prevent re-entrancy if already stopping
        if (context.State == Models.PlayerState.Error || context.State == Models.PlayerState.Stopped)
        {
            _logger.LogDebug("Player '{Name}' already in {State} state, skipping internal stop", name, context.State);
            return;
        }

        _logger.LogInformation("Internal stop for player '{Name}': {Reason}", name, reason);

        // Notify trigger service that player stopped
        _triggerService.OnPlayerStopped(name, context.Config.DeviceId);

        try
        {
            // Update state to error first
            context.State = Models.PlayerState.Error;
            context.ErrorMessage = reason;

            // Stop the pipeline gracefully
            try
            {
                await context.Pipeline.StopAsync().WaitAsync(DisposalTimeout);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Timeout stopping pipeline for player '{Name}'", name);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error stopping pipeline for player '{Name}'", name);
            }

            // Disconnect from server gracefully
            try
            {
                await context.Client.DisconnectAsync("restart").WaitAsync(DisposalTimeout);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Timeout disconnecting player '{Name}'", name);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disconnecting player '{Name}'", name);
            }

            _logger.LogInformation("Player '{Name}' stopped due to error. Use restart to reconnect.", name);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during internal stop of player '{Name}'", name);
        }
        finally
        {
            // Always broadcast status update
            _ = BroadcastStatusAsync();
        }
    }

    /// <summary>
    /// Broadcasts the current player status to all connected SignalR clients.
    /// </summary>
    private async Task BroadcastStatusAsync()
    {
        try
        {
            var players = GetAllPlayers();
            await _hubContext.BroadcastStatusUpdateAsync(players);
            PlayersChanged?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to broadcast player status update");
        }
    }

    #region Reconnection Methods

    /// <summary>
    /// Attempts lightweight reconnect by reusing existing SDK components.
    /// Audio continues playing from the 30s buffer while the WebSocket reconnects.
    /// Falls back to full teardown if the 60s window expires.
    /// </summary>
    private async Task AttemptLightweightReconnectAsync(
        string name, PlayerContext context, PlayerConfiguration config)
    {
        var attempt = 0;

        while (context.DisconnectedAt != null &&
               DateTime.UtcNow - context.DisconnectedAt.Value <= LightweightReconnectTimeout &&
               !context.Cts.Token.IsCancellationRequested)
        {
            attempt++;

            try
            {
                // Resolve server URI
                Uri? serverUri = null;
                if (!string.IsNullOrEmpty(config.Server))
                {
                    serverUri = new Uri(config.Server);
                }
                else
                {
                    try
                    {
                        serverUri = await GetOrDiscoverServerAsync(context.Cts.Token);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Player '{Name}': mDNS discovery failed during lightweight reconnect", name);
                    }
                }

                if (serverUri == null)
                {
                    _logger.LogDebug("Player '{Name}': no server URI found, will retry", name);
                }
                else
                {
                    _logger.LogInformation(
                        "Player '{Name}': lightweight reconnect attempt {Attempt} to {Uri}",
                        name, attempt, serverUri);

                    // Reuse existing client — ConnectAsync creates new WebSocket, re-handshakes,
                    // SDK resets clock sync and calls Pipeline.NotifyReconnect() automatically
                    if (!await TryHandshakeAsync(context, serverUri, context.Cts.Token))
                        return;

                    // Success — clear disconnect timestamp
                    context.DisconnectedAt = null;
                    context.ConnectedAt = DateTime.UtcNow;
                    context.ConnectedAddress = $"{serverUri.Host}:{serverUri.Port}";
                    context.ServerName = context.Client.ServerName;
                    context.ErrorMessage = null;

                    _logger.LogInformation(
                        "Player '{Name}': lightweight reconnect succeeded after {Attempt} attempt(s), pipeline preserved",
                        name, attempt);

                    _ = BroadcastStatusAsync();
                    return;
                }
            }
            catch (OperationCanceledException) when (context.Cts.Token.IsCancellationRequested)
            {
                _logger.LogDebug("Player '{Name}': lightweight reconnect cancelled", name);
                return;
            }
            catch (Exception ex)
            {
                var elapsed = DateTime.UtcNow - context.DisconnectedAt!.Value;
                var remaining = LightweightReconnectTimeout - elapsed;

                _logger.LogWarning(
                    "Player '{Name}': lightweight reconnect attempt {Attempt} failed ({Remaining:F0}s remaining): {Message}",
                    name, attempt, remaining.TotalSeconds, ex.Message);

                if (remaining <= TimeSpan.Zero)
                    break;
            }

            // Exponential backoff: 1s, 2s, 4s, 8s... capped at 15s
            var delay = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt - 1), 15));
            var timeRemaining = LightweightReconnectTimeout - (DateTime.UtcNow - context.DisconnectedAt!.Value);
            if (delay > timeRemaining)
                delay = timeRemaining > TimeSpan.Zero ? timeRemaining : TimeSpan.Zero;

            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, context.Cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        // Lightweight window expired — fall back to full teardown
        if (context.DisconnectedAt != null)
        {
            _logger.LogWarning(
                "Player '{Name}': lightweight reconnect window expired after {Attempt} attempts, falling back to full teardown",
                name, attempt);

            context.DisconnectedAt = null;

            // Small delay to let any pending operations complete
            await Task.Delay(100);
            await RemoveAndDisposePlayerAsync(name);
            QueueForReconnection(config);
        }
    }

    /// <summary>
    /// Queues a player for automatic reconnection.
    /// </summary>
    private void QueueForReconnection(PlayerConfiguration config, bool mdnsOnly = false)
    {
        if (_disposed)
            return;

        var state = _pendingReconnections.GetOrAdd(config.Name, _ => new ReconnectionState(config));

        if (mdnsOnly)
        {
            // mDNS-only mode: no polling retries, just wait passively for mDNS watch.
            // NextRetryTime set to MaxValue so the polling loop never picks this up.
            _pendingReconnections[config.Name] = state with
            {
                RetryCount = 0,
                NextRetryTime = DateTime.MaxValue,
                MdnsOnly = true
            };

            _logger.LogInformation(
                "Player '{Name}' waiting for server discovery via mDNS (no active retries)",
                config.Name);
        }
        else
        {
            // Normal reconnection: exponential backoff polling + mDNS watch
            var delay = CalculateBackoffDelay(state.RetryCount);
            var nextRetry = DateTime.UtcNow.Add(delay);

            _pendingReconnections[config.Name] = state with
            {
                RetryCount = state.RetryCount + 1,
                NextRetryTime = nextRetry,
                MdnsOnly = false
            };

            _logger.LogInformation(
                "Player '{Name}' queued for reconnection (attempt {Attempt}, next retry in {Delay:F0}s)",
                config.Name, state.RetryCount + 1, delay.TotalSeconds);
        }

        // Start mDNS watch to detect server reappearance immediately
        StartMdnsWatch();

        // Broadcast status so UI shows reconnection state
        _ = BroadcastStatusAsync();
    }

    /// <summary>
    /// Removes a player from the reconnection queue.
    /// </summary>
    private void RemoveFromReconnectionQueue(string name)
    {
        if (_pendingReconnections.TryRemove(name, out _))
        {
            _logger.LogDebug("Player '{Name}' removed from reconnection queue", name);

            // Stop mDNS watch if no more players are pending
            if (_pendingReconnections.IsEmpty)
            {
                StopMdnsWatch();
            }
        }
    }

    /// <summary>
    /// Starts continuous mDNS discovery to detect when a server reappears.
    /// When a server is found, all pending players' backoff timers are reset
    /// to trigger immediate reconnection.
    /// </summary>
    private void StartMdnsWatch()
    {
        if (_mdnsWatchActive || _disposed)
            return;

        _mdnsWatchActive = true;
        // Subscribe to both Found (new server) and Updated (returning server already in cache)
        _serverDiscovery.ServerFound += OnMdnsServerFound;
        _serverDiscovery.ServerUpdated += OnMdnsServerFound;
        _serverDiscovery.StartAsync().ContinueWith(t =>
        {
            if (t.IsFaulted)
                _logger.LogWarning(t.Exception, "Failed to start mDNS watch");
            else
                _logger.LogInformation("mDNS watch started - listening for server reappearance");
        });
    }

    /// <summary>
    /// Stops continuous mDNS discovery when no players are pending reconnection.
    /// </summary>
    private void StopMdnsWatch()
    {
        if (!_mdnsWatchActive)
            return;

        _mdnsWatchActive = false;
        _serverDiscovery.ServerFound -= OnMdnsServerFound;
        _serverDiscovery.ServerUpdated -= OnMdnsServerFound;
        _serverDiscovery.StopAsync().ContinueWith(t =>
        {
            if (t.IsFaulted)
                _logger.LogWarning(t.Exception, "Failed to stop mDNS watch");
            else
                _logger.LogDebug("mDNS watch stopped");
        });
    }

    /// <summary>
    /// Called when mDNS discovers a server while players are pending reconnection.
    /// Resets all pending players' backoff timers to trigger immediate reconnection.
    /// </summary>
    private void OnMdnsServerFound(object? sender, DiscoveredServer server)
    {
        var pendingCount = _pendingReconnections.Count;
        if (pendingCount == 0)
            return;

        _logger.LogInformation(
            "mDNS discovered server '{Name}' at {Host}:{Port} - triggering immediate reconnection for {Count} player(s)",
            server.Name, server.Host, server.Port, pendingCount);

        // Stop watching now that we've found the server.
        // If reconnection fails, QueueForReconnection will restart the watch.
        StopMdnsWatch();

        // Cache the discovered server URI so reconnection attempts use it directly
        var host = server.IpAddresses.FirstOrDefault() ?? server.Host;
        _cachedServerUri = new Uri($"ws://{host}:{server.Port}/sendspin");
        _cachedServerUriExpiry = DateTime.UtcNow.Add(CachedServerTtl);

        // Reset all pending players' backoff timers to now and clear mDNS-only mode.
        // After mDNS discovery, if connection still fails, normal backoff retries kick in.
        foreach (var kvp in _pendingReconnections)
        {
            if (kvp.Value.HandshakePlayer != null)
                continue;

            _pendingReconnections.TryUpdate(kvp.Key, kvp.Value with
            {
                NextRetryTime = DateTime.UtcNow,
                MdnsOnly = false
            }, kvp.Value);
        }

        // Wake the reconnection loop immediately instead of waiting for the 1s poll
        SignalReconnectionLoop();

        _ = BroadcastStatusAsync();
    }

    /// <summary>
    /// Calculates exponential backoff delay for reconnection attempts.
    /// </summary>
    private static TimeSpan CalculateBackoffDelay(int retryCount)
    {
        // Exponential backoff: 5s, 10s, 20s, 40s, 80s, 120s (max)
        var delaySeconds = InitialReconnectDelay.TotalSeconds * Math.Pow(2, retryCount);
        var cappedSeconds = Math.Min(delaySeconds, MaxReconnectDelay.TotalSeconds);
        return TimeSpan.FromSeconds(cappedSeconds);
    }

    /// <summary>
    /// Wakes the reconnection loop to process pending players immediately.
    /// Called by OnMdnsServerFound when a server is discovered.
    /// </summary>
    private void SignalReconnectionLoop()
    {
        // Release the semaphore if it's not already signaled (max count is 1)
        try
        { _reconnectionSignal.Release(); }
        catch (SemaphoreFullException) { /* Already signaled */ }
    }

    /// <summary>
    /// Background task that processes pending reconnection attempts.
    /// Wakes on 1-second polling interval OR immediately when signaled (e.g. mDNS discovery).
    /// </summary>
    private async Task ProcessReconnectionsAsync(CancellationToken ct)
    {
        _logger.LogDebug("Reconnection background task started");

        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                // Wait up to 1 second, but wake immediately if signaled
                try
                { await _reconnectionSignal.WaitAsync(TimeSpan.FromSeconds(1), ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

                var now = DateTime.UtcNow;
                var playersToReconnect = _pendingReconnections
                    .Where(kvp => kvp.Value.NextRetryTime <= now && !kvp.Value.WasUserStopped)
                    .Select(kvp => (kvp.Key, kvp.Value))
                    .ToList();

                if (playersToReconnect.Count == 0)
                    continue;

                // Reconnect all ready players concurrently
                var tasks = new List<Task>();
                foreach (var (name, state) in playersToReconnect)
                {
                    if (ct.IsCancellationRequested || _disposed)
                        break;

                    // Check if max attempts reached (if configured)
                    if (MaxReconnectAttempts > 0 && state.RetryCount >= MaxReconnectAttempts)
                    {
                        _logger.LogWarning(
                            "Player '{Name}' exceeded max reconnection attempts ({Max}), giving up",
                            name, MaxReconnectAttempts);
                        _pendingReconnections.TryRemove(name, out _);
                        continue;
                    }

                    tasks.Add(TryReconnectPlayerAsync(name, state, ct));
                }

                if (tasks.Count > 0)
                    await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in reconnection background task");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }

        _logger.LogDebug("Reconnection background task stopped");
    }

    /// <summary>
    /// Attempts to reconnect a single player.
    /// </summary>
    private async Task TryReconnectPlayerAsync(string name, ReconnectionState state, CancellationToken ct)
    {
        // Keep the failed player visible and stoppable while probing for a server upgrade.
        if (state.HandshakePlayer is { } context)
        {
            var next = state with
            {
                RetryCount = state.RetryCount + 1,
                NextRetryTime = DateTime.UtcNow + HandshakeRetryInterval
            };
            if (_pendingReconnections.TryUpdate(name, next, state) && !context.Cts.IsCancellationRequested)
                await ConnectPlayerAsync(name, context, context.Cts.Token);
            return;
        }

        _logger.LogInformation("Attempting to reconnect player '{Name}' (attempt {Attempt})",
            name, state.RetryCount);

        try
        {
            // Check if player exists and remove it first (cleanup failed state)
            if (_players.ContainsKey(name))
            {
                _logger.LogDebug("Removing existing failed player '{Name}' before reconnection attempt", name);
                await RemoveAndDisposePlayerAsync(name);
            }

            // Only invalidate cached server URI if the mDNS watch hasn't found a server.
            // If the watch already found one, use that cached URI for fast reconnection.
            if (!_mdnsWatchActive || _cachedServerUri == null)
            {
                _cachedServerUri = null;
            }

            var request = new PlayerCreateRequest
            {
                Name = state.Config.Name,
                Device = state.Config.PortAudioDeviceIndex?.ToString() ?? state.Config.Device,
                ClientId = ClientIdGenerator.Generate(state.Config.Name),
                ServerUrl = state.Config.Server,
                Volume = state.Config.Volume ?? 100,
                DelayMs = state.Config.OutputDelayMs ?? 0,
                AdvertisedFormat = state.Config.AdvertisedFormat,
                Persist = false // Already persisted
            };

            await CreatePlayerAsync(request, ct);

            // CreatePlayerAsync returns before the connection completes (it's fire-and-forget).
            // Wait for the actual connection to succeed or fail before deciding.
            var connected = await WaitForPlayerConnectionAsync(name, TimeSpan.FromSeconds(20), ct);
            if (_players.TryGetValue(name, out var player) && player.IncompatibleServer)
                return;

            if (connected)
            {
                _pendingReconnections.TryRemove(name, out _);
                _logger.LogInformation("Player '{Name}' reconnected successfully after {Attempts} attempt(s)",
                    name, state.RetryCount);
            }
            else
            {
                throw new InvalidOperationException("Connection did not succeed within timeout");
            }
        }
        catch (EntityAlreadyExistsException)
        {
            // Player was created by another path, remove from queue
            _pendingReconnections.TryRemove(name, out _);
            _logger.LogDebug("Player '{Name}' already exists, removing from reconnection queue", name);
        }
        catch (ArgumentException ex)
        {
            // Device validation failed - stop reconnecting, let user fix config
            _pendingReconnections.TryRemove(name, out _);
            _logger.LogError(ex,
                "Reconnection stopped for player '{Name}': {Message}. " +
                "Player will remain in error state until manually fixed.",
                name, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Reconnection attempt {Attempt} failed for player '{Name}': {Message}",
                state.RetryCount, name, ex.Message);
            _logger.LogDebug(ex, "Player '{Name}' reconnection failure details", name);

            // Remove the failed player so the UI shows "Reconnecting (attempt N)"
            // instead of "Error: ..." during the backoff period. Without this cleanup,
            // the player sits in _players with Error state and the API shows the live
            // player state instead of the reconnection queue state.
            if (_players.ContainsKey(name))
                await RemoveAndDisposePlayerAsync(name);

            // Queue next attempt with incremented retry count
            QueueForReconnection(state.Config);
        }
    }

    /// <summary>
    /// Waits for a player's background connection to reach a terminal state.
    /// CreatePlayerAsync starts the connection via fire-and-forget, so we need
    /// to poll the player state to know if it actually connected.
    /// </summary>
    private async Task<bool> WaitForPlayerConnectionAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.Add(timeout);

        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(500, ct);

            if (!_players.TryGetValue(name, out var ctx))
                return false; // Player was removed (disposed during connection)

            if (ctx.State is Models.PlayerState.Connected or Models.PlayerState.Playing or Models.PlayerState.Buffering)
                return true;

            if (ctx.State is Models.PlayerState.Error or Models.PlayerState.Stopped)
                return false;
        }

        return false;
    }

    #endregion

    #region IDisposable

    /// <summary>
    /// Synchronously disposes of all managed resources.
    /// WARNING: This method blocks until all resources are disposed or timeout occurs.
    /// Prefer using DisposeAsync when possible to avoid potential deadlocks.
    /// </summary>
    public void Dispose()
    {
        List<PlayerContext> contextsToDispose;

        lock (_playersLock)
        {
            if (_disposed)
                return;
            _disposed = true;

            // Stop reconnection task
            _reconnectionCts?.Cancel();
            _pendingReconnections.Clear();
            _devicePendingPlayers.Clear();

            // Take snapshot and clear while holding lock
            // This prevents race conditions with concurrent player operations
            contextsToDispose = _players.Values.ToList();
            _players.Clear();
        }

        // Unsubscribe from device change events
        if (_subscriptionService != null)
        {
            _subscriptionService.SinkAppeared -= OnSinkAppeared;
            _subscriptionService.SinkDisappeared -= OnSinkDisappeared;
        }

        // Stop mDNS watch outside lock
        StopMdnsWatch();

        // Dispose outside lock to avoid potential deadlocks
        foreach (var context in contextsToDispose)
        {
            // Unsubscribe event handlers first to prevent memory leaks and disposal crashes
            UnwireEvents(context);
            context.Cts.Cancel();
            try
            {
                // Use Task.Run to avoid sync context deadlocks when calling async dispose methods
                // Note: .Wait() is used here because Dispose() must be synchronous per IDisposable contract
                Task.Run(() => DisposePlayerContextAsync(context)).Wait(DisposalTimeout);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing player context");
            }
        }

        _reconnectionSignal.Dispose();
        _sinkEventLock.Dispose();
        _logger.LogInformation("PlayerManagerService disposed");
    }

    /// <summary>
    /// Asynchronously disposes of all managed resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        List<PlayerContext> contextsToDispose;

        lock (_playersLock)
        {
            if (_disposed)
                return;
            _disposed = true;

            // Stop reconnection task
            _reconnectionCts?.Cancel();
            _pendingReconnections.Clear();
            _devicePendingPlayers.Clear();

            // Take snapshot and clear while holding lock
            // This prevents race conditions with concurrent player operations
            contextsToDispose = _players.Values.ToList();
            _players.Clear();
        }

        // Unsubscribe from device change events
        if (_subscriptionService != null)
        {
            _subscriptionService.SinkAppeared -= OnSinkAppeared;
            _subscriptionService.SinkDisappeared -= OnSinkDisappeared;
        }

        // Stop mDNS watch outside lock
        StopMdnsWatch();

        // Dispose outside lock to avoid potential deadlocks
        foreach (var context in contextsToDispose)
        {
            // Unsubscribe event handlers first to prevent memory leaks and disposal crashes
            UnwireEvents(context);
            context.Cts.Cancel();
            try
            {
                await DisposePlayerContextAsync(context);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing player context");
            }
        }

        _reconnectionSignal.Dispose();
        _sinkEventLock.Dispose();
        _logger.LogInformation("PlayerManagerService disposed asynchronously");
    }

    #endregion
}
