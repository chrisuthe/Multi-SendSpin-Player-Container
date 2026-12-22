using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using MultiRoomAudio.Hubs;
using MultiRoomAudio.Models;
using MultiRoomAudio.Relay;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using Timer = System.Timers.Timer;

namespace MultiRoomAudio.Services;

/// <summary>
/// Manages 12V trigger relays for amplifier zones.
/// Maps custom sinks to relay channels and controls power based on playback state.
/// Supports multiple relay boards simultaneously.
/// </summary>
public class TriggerService : IAsyncDisposable
{
    private readonly ILogger<TriggerService> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly CustomSinksService _sinksService;
    private readonly IRelayDeviceEnumerator _deviceEnumerator;
    private readonly IRelayBoardFactory _boardFactory;
    private readonly IHubContext<PlayerStatusHub>? _hubContext;
    private readonly string _configPath;
    private readonly IDeserializer _deserializer;
    private readonly ISerializer _serializer;
    // Configuration changes and timer callbacks must agree on which board/channel is live.
    private readonly object _stateLock = new();

    // Multi-board support: Dictionary of board ID -> relay board instance
    private readonly Dictionary<string, IRelayBoard> _relayBoards = new();
    private readonly Dictionary<string, TriggerFeatureState> _boardStates = new();
    private readonly Dictionary<string, string?> _boardErrors = new();

    private TriggerFeatureConfiguration _config = new();
    private bool _disposed;

    /// <summary>
    /// Raised whenever a relay/channel or board state changes (auto on/off, off-timer,
    /// manual control, override, connect/disconnect). The MQTT bridge subscribes to
    /// publish amp state without polling.
    /// </summary>
    public event Action? TriggersChanged;

    private void RaiseTriggersChanged() => TriggersChanged?.Invoke();

    // Track active triggers and their off timers using composite key (boardId, channel)
    private readonly ConcurrentDictionary<(string BoardId, int Channel), TriggerChannelState> _channelStates = new();

    /// <summary>
    /// Internal state for a trigger channel.
    /// </summary>
    private class TriggerChannelState
    {
        public bool IsActive { get; set; }
        public DateTime? LastActivated { get; set; }
        public Timer? OffDelayTimer { get; set; }
        public Timer? OnDelayTimer { get; set; }
        public Dictionary<string, string> Players { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ActivePlayerCount => Players.Count;
        public bool IsOverridden { get; set; }

        public void CancelOnTimer()
        {
            OnDelayTimer?.Dispose();
            OnDelayTimer = null;
        }
    }

    public TriggerService(
        ILogger<TriggerService> logger,
        ILoggerFactory loggerFactory,
        CustomSinksService sinksService,
        EnvironmentService environment,
        IRelayDeviceEnumerator deviceEnumerator,
        IRelayBoardFactory boardFactory,
        IHubContext<PlayerStatusHub>? hubContext = null)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _sinksService = sinksService;
        _deviceEnumerator = deviceEnumerator;
        _boardFactory = boardFactory;
        _hubContext = hubContext;
        _configPath = Path.Combine(environment.ConfigPath, "triggers.yaml");

        _deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();

        _serializer = new SerializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull | DefaultValuesHandling.OmitDefaults)
            .Build();
    }

    #region Lifecycle

    /// <summary>
    /// Loads trigger configuration and connects to relay boards.
    /// Called by StartupOrchestrator during background initialization.
    /// </summary>
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Trigger service initializing...");

        // Load configuration (with migration if needed)
        _config = LoadConfiguration();

        if (_config.Enabled)
        {
            _logger.LogInformation("Trigger feature enabled, connecting to {Count} configured boards...", _config.Boards.Count);
            // Connect to all configured boards
            var connected = 0;
            foreach (var boardConfig in _config.Boards)
            {
                if (ConnectBoard(boardConfig.BoardId))
                    connected++;
            }
            _logger.LogInformation("Trigger initialization complete: {Connected}/{Total} boards connected",
                connected, _config.Boards.Count);
        }
        else
        {
            _logger.LogInformation("Trigger feature is disabled in configuration");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Gracefully stops all relay boards and applies shutdown behavior.
    /// Called by StartupOrchestrator during shutdown.
    /// </summary>
    public Task ShutdownAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Trigger service shutting down ({Count} boards)...", _relayBoards.Count);

        lock (_stateLock)
        {
            ClearChannelStates();
        }

        // Apply shutdown behavior for each board and dispose
        foreach (var boardConfig in _config.Boards)
        {
            if (_relayBoards.TryGetValue(boardConfig.BoardId, out var board))
            {
                ApplyShutdownBehavior(board, boardConfig);
                board.Dispose();
                _logger.LogDebug("Board disconnected: '{BoardId}'", boardConfig.BoardId);
            }
        }
        _relayBoards.Clear();
        _boardStates.Clear();
        _boardErrors.Clear();

        _logger.LogInformation("Trigger service shutdown complete");
        return Task.CompletedTask;
    }

    private void ClearChannelStates(string? boardId = null)
    {
        foreach (var (key, state) in _channelStates)
        {
            if (boardId != null && key.BoardId != boardId)
                continue;
            state.CancelOnTimer();
            CancelOffTimer(key.BoardId, key.Channel);
            _channelStates.TryRemove(key, out _);
        }
    }

    #endregion

    #region Public API - Feature Status

    /// <summary>
    /// Get the current status of the trigger feature (all boards).
    /// Also attempts to reconnect any disconnected boards.
    /// </summary>
    public TriggerFeatureResponse GetStatus()
    {
        // Attempt to reconnect any disconnected boards
        foreach (var boardConfig in _config.Boards)
        {
            if (_boardStates.TryGetValue(boardConfig.BoardId, out var state)
                && state == TriggerFeatureState.Disconnected)
            {
                TryGetOrReconnectBoard(boardConfig.BoardId);
            }
        }

        var boardResponses = new List<TriggerBoardResponse>();

        foreach (var boardConfig in _config.Boards)
        {
            var boardResponse = GetBoardStatus(boardConfig.BoardId);
            if (boardResponse != null)
            {
                boardResponses.Add(boardResponse);
            }
        }

        var totalChannels = _config.Boards.Sum(b => b.ChannelCount);

        return new TriggerFeatureResponse(
            Enabled: _config.Enabled,
            Boards: boardResponses,
            TotalChannels: totalChannels
        );
    }

    /// <summary>
    /// Get status for a specific board.
    /// </summary>
    public TriggerBoardResponse? GetBoardStatus(string boardId)
    {
        var boardConfig = _config.Boards.FirstOrDefault(b => b.BoardId == boardId);
        if (boardConfig == null)
            return null;

        _relayBoards.TryGetValue(boardId, out var relayBoard);
        _boardStates.TryGetValue(boardId, out var state);
        _boardErrors.TryGetValue(boardId, out var errorMessage);

        var isConnected = relayBoard?.IsConnected ?? false;
        var isPortBased = boardId.StartsWith("USB:") || boardId.StartsWith("FTDI:", StringComparison.OrdinalIgnoreCase);

        var triggers = new List<TriggerResponse>();
        for (int channel = 1; channel <= boardConfig.ChannelCount; channel++)
        {
            var config = boardConfig.Triggers.FirstOrDefault(t => t.Channel == channel)
                ?? new TriggerConfiguration { Channel = channel };

            var channelState = _channelStates.GetValueOrDefault((boardId, channel)) ?? new TriggerChannelState();

            // Resolve display names for each assigned sink.
            var sinkNames = config.CustomSinkNames ?? new List<string>();
            var sinkDisplayNames = sinkNames
                .Select(n =>
                {
                    var sink = _sinksService.GetSink(n);
                    return sink?.Description ?? sink?.Name ?? n;
                })
                .ToList();

            var relayState = relayBoard?.GetRelay(channel) ?? RelayState.Unknown;

            triggers.Add(new TriggerResponse(
                Channel: channel,
                CustomSinkNames: sinkNames,
                CustomSinkDisplayNames: sinkDisplayNames,
                OffDelaySeconds: config.OffDelaySeconds,
                OnDelaySeconds: config.OnDelaySeconds,
                ZoneName: config.ZoneName,
                RelayState: relayState,
                IsActive: channelState.IsActive,
                LastActivated: channelState.LastActivated,
                ScheduledOffTime: channelState.OffDelayTimer?.Enabled == true
                    ? channelState.LastActivated?.AddSeconds(config.OffDelaySeconds)
                    : null,
                IsOverridden: channelState.IsOverridden
            ));
        }

        return new TriggerBoardResponse(
            BoardId: boardId,
            DisplayName: boardConfig.DisplayName,
            BoardType: boardConfig.BoardType,
            IsConnected: isConnected,
            State: state,
            ChannelCount: boardConfig.ChannelCount,
            UsbPath: boardConfig.UsbPath,
            IsPortBased: isPortBased,
            ErrorMessage: errorMessage,
            Triggers: triggers,
            CurrentRelayStates: relayBoard?.CurrentState ?? 0,
            StartupBehavior: boardConfig.StartupBehavior,
            ShutdownBehavior: boardConfig.ShutdownBehavior,
            SerialNumber: FtdiDeviceInfo.SerialFromId(boardId) ?? relayBoard?.SerialNumber,
            Gpio: boardConfig.Gpio
        );
    }

    #endregion

    #region Public API - Feature Enable/Disable

    /// <summary>
    /// Enable or disable the trigger feature (affects all boards).
    /// </summary>
    public bool SetEnabled(bool enabled)
    {
        lock (_stateLock)
        {
            _config.Enabled = enabled;

            if (enabled)
            {
                // Connect to all configured boards
                foreach (var boardConfig in _config.Boards)
                {
                    ConnectBoard(boardConfig.BoardId);
                }
                SaveConfiguration();
                return true;
            }
            else
            {
                // Disable: turn off all relays and disconnect all boards
                ClearChannelStates();
                var boardCount = _relayBoards.Count;
                foreach (var board in _relayBoards.Values)
                {
                    board.AllOff();
                    board.Dispose();
                }
                _relayBoards.Clear();
                _boardStates.Clear();
                _boardErrors.Clear();

                SaveConfiguration();
                _logger.LogInformation("Trigger feature disabled: disconnected {Count} boards, all relays OFF", boardCount);
                return true;
            }
        }
    }

    #endregion

    #region Public API - Board Management

    /// <summary>
    /// Add a new relay board.
    /// </summary>
    public bool AddBoard(string boardId, string? displayName, int channelCount, RelayBoardType boardType = RelayBoardType.Unknown,
        GpioSettings? gpio = null)
    {
        if (string.IsNullOrWhiteSpace(boardId))
            throw new ArgumentException("Board ID is required", nameof(boardId));

        if (!ValidChannelCounts.IsValid(channelCount))
            channelCount = ValidChannelCounts.Clamp(channelCount);

        // Infer board type from ID if not specified
        if (boardType == RelayBoardType.Unknown)
        {
            if (boardId.StartsWith("HID:", StringComparison.OrdinalIgnoreCase))
                boardType = RelayBoardType.UsbHid;
            else if (boardId.StartsWith("MODBUS:", StringComparison.OrdinalIgnoreCase))
                boardType = RelayBoardType.Modbus;
            else if (boardId.StartsWith("VIRTUAL:", StringComparison.OrdinalIgnoreCase))
                boardType = RelayBoardType.Virtual;
            else if (boardId.StartsWith("GPIO:", StringComparison.OrdinalIgnoreCase))
                boardType = RelayBoardType.Gpio;
            else
                boardType = RelayBoardType.Ftdi;
        }

        lock (_stateLock)
        {
            // Check if board already exists
            if (_config.Boards.Any(b => b.BoardId == boardId))
            {
                _logger.LogWarning("Board '{BoardId}' already exists", boardId);
                return false;
            }

            if (boardType == RelayBoardType.Gpio)
            {
                if (GpioSettings.Validate(gpio) is string error)
                    throw new ArgumentException(error);
                if (_config.Boards.Any(b => b.Gpio?.Lines?.Intersect(gpio!.Lines).Any() == true))
                    throw new ArgumentException("A GPIO line is already assigned to another board.");
                channelCount = gpio!.Lines.Length;
            }

            var boardConfig = new TriggerBoardConfiguration
            {
                BoardId = boardId,
                Gpio = boardType == RelayBoardType.Gpio ? gpio : null,
                DisplayName = displayName,
                BoardType = boardType,
                ChannelCount = channelCount,
                UsbPath = boardId.StartsWith("USB:") ? boardId.Substring(4) : null
            };

            _config.Boards.Add(boardConfig);

            // Initialize channel states for this board
            for (int i = 1; i <= 16; i++)
            {
                _channelStates.TryAdd((boardId, i), new TriggerChannelState());
            }

            // Connect if feature is enabled
            if (_config.Enabled)
            {
                ConnectBoard(boardId);
            }

            SaveConfiguration();
            _logger.LogInformation("Added {BoardType} board '{BoardId}' ({DisplayName}) with {Channels} channels",
                boardType, boardId, displayName ?? boardId, channelCount);

            return true;
        }
    }

    /// <summary>
    /// Remove a relay board.
    /// </summary>
    public bool RemoveBoard(string boardId)
    {
        lock (_stateLock)
        {
            var boardConfig = _config.Boards.FirstOrDefault(b => b.BoardId == boardId);
            if (boardConfig == null)
            {
                _logger.LogWarning("Board '{BoardId}' not found", boardId);
                return false;
            }

            // Disconnect and turn off relays
            if (_relayBoards.TryGetValue(boardId, out var board))
            {
                board.AllOff();
                board.Dispose();
                _relayBoards.Remove(boardId);
            }
            _boardStates.Remove(boardId);
            _boardErrors.Remove(boardId);

            ClearChannelStates(boardId);

            _config.Boards.Remove(boardConfig);
            SaveConfiguration();

            _logger.LogInformation("Removed board '{BoardId}'", boardId);
            return true;
        }
    }

    /// <summary>
    /// Update a board's settings.
    /// </summary>
    public bool UpdateBoard(string boardId, string? displayName, int? channelCount, RelayStartupBehavior? startupBehavior = null, RelayStartupBehavior? shutdownBehavior = null)
    {
        lock (_stateLock)
        {
            var boardConfig = _config.Boards.FirstOrDefault(b => b.BoardId == boardId);
            if (boardConfig == null)
            {
                _logger.LogWarning("Board '{BoardId}' not found", boardId);
                return false;
            }

            if (displayName != null)
            {
                boardConfig.DisplayName = displayName;
            }

            if (channelCount.HasValue && boardConfig.Gpio == null)
            {
                var newCount = ValidChannelCounts.IsValid(channelCount.Value)
                    ? channelCount.Value
                    : ValidChannelCounts.Clamp(channelCount.Value);

                var oldCount = boardConfig.ChannelCount;
                boardConfig.ChannelCount = newCount;

                // If reducing channels, turn off relays beyond new count
                if (newCount < oldCount && _relayBoards.TryGetValue(boardId, out var board))
                {
                    for (int ch = newCount + 1; ch <= oldCount; ch++)
                    {
                        CancelOffTimer(boardId, ch);
                        board.SetRelay(ch, false);
                        if (_channelStates.TryGetValue((boardId, ch), out var state))
                        {
                            state.IsActive = false;
                            state.CancelOnTimer();
                            state.Players.Clear();
                        }
                    }
                    // Remove trigger configs beyond new count
                    boardConfig.Triggers.RemoveAll(t => t.Channel > newCount);
                }
            }

            if (startupBehavior.HasValue)
            {
                boardConfig.StartupBehavior = startupBehavior.Value;
                _logger.LogInformation("Board '{BoardId}' startup behavior set to {Behavior}", boardId, startupBehavior.Value);
            }

            if (shutdownBehavior.HasValue)
            {
                boardConfig.ShutdownBehavior = shutdownBehavior.Value;
                _logger.LogInformation("Board '{BoardId}' shutdown behavior set to {Behavior}", boardId, shutdownBehavior.Value);
            }

            SaveConfiguration();
            return true;
        }
    }

    /// <summary>
    /// Reconnect a specific board.
    /// </summary>
    public bool ReconnectBoard(string boardId)
    {
        var boardConfig = _config.Boards.FirstOrDefault(b => b.BoardId == boardId);
        if (boardConfig == null)
        {
            _logger.LogWarning("Board '{BoardId}' not found", boardId);
            return false;
        }

        // Don't apply startup behavior on manual reconnect - preserve current relay state
        return ConnectBoard(boardId, applyStartupBehavior: false);
    }

    #endregion

    #region Public API - Channel Configuration

    /// <summary>
    /// Configure a trigger channel on a specific board.
    /// </summary>
    /// <param name="zoneName">
    /// Null leaves the existing zone name unchanged; an empty/whitespace string clears it.
    /// Callers that omit the field (the web UI does) must not wipe a name set via the API.
    /// </param>
    public bool ConfigureTrigger(string boardId, int channel, List<string> customSinkNames, int offDelaySeconds, string? zoneName, double? onDelaySeconds = null)
    {
        if (onDelaySeconds is double delay && (!double.IsFinite(delay) || delay < 0 || delay > 3600))
            throw new ArgumentOutOfRangeException(nameof(onDelaySeconds), "On delay must be between 0 and 3600 seconds.");

        var boardConfig = _config.Boards.FirstOrDefault(b => b.BoardId == boardId);
        if (boardConfig == null)
            throw new ArgumentException($"Board '{boardId}' not found", nameof(boardId));

        if (channel < 1 || channel > boardConfig.ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel), $"Channel must be between 1 and {boardConfig.ChannelCount}");

        var sinks = customSinkNames ?? new List<string>();

        lock (_stateLock)
        {
            var trigger = boardConfig.Triggers.FirstOrDefault(t => t.Channel == channel);
            if (trigger == null)
            {
                trigger = new TriggerConfiguration { Channel = channel };
                boardConfig.Triggers.Add(trigger);
            }

            // Validate each sink exists (warn but do not fail — a sink may be created later).
            foreach (var sinkName in sinks)
            {
                if (_sinksService.GetSink(sinkName) == null)
                {
                    _logger.LogWarning("Custom sink '{SinkName}' not found for trigger {BoardId}/{Channel}",
                        sinkName, boardId, channel);
                }
            }

            trigger.CustomSinkNames = sinks;
            trigger.OffDelaySeconds = offDelaySeconds;
            trigger.OnDelaySeconds = onDelaySeconds ?? trigger.OnDelaySeconds;
            PrunePendingPlayers(boardId, trigger);

            // Null means "not supplied" — preserve whatever is stored. Only an explicit
            // empty string clears the name.
            if (zoneName != null)
            {
                trigger.ZoneName = string.IsNullOrWhiteSpace(zoneName) ? null : zoneName;
            }

            // If unassigning (no sinks), turn off the relay and cancel timer.
            if (sinks.Count == 0)
            {
                CancelOffTimer(boardId, channel);
                if (_relayBoards.TryGetValue(boardId, out var board))
                {
                    board.SetRelay(channel, false);
                }
                if (_channelStates.TryGetValue((boardId, channel), out var state))
                {
                    state.IsActive = false;
                    state.Players.Clear();
                }
            }

            SaveConfiguration();
            _logger.LogInformation("Trigger {BoardId}/{Channel} configured: sinks=[{Sinks}], delay={Delay}s, zone={Zone}",
                boardId, channel, string.Join(", ", sinks), offDelaySeconds, trigger.ZoneName ?? "(none)");

            return true;
        }
    }

    /// <summary>
    /// Manually control a relay (for testing).
    /// </summary>
    public bool ManualControl(string boardId, int channel, bool on)
    {
        lock (_stateLock)
        {
            return ManualControlLocked(boardId, channel, on);
        }
    }

    private bool ManualControlLocked(string boardId, int channel, bool on)
    {
        var boardConfig = _config.Boards.FirstOrDefault(b => b.BoardId == boardId);
        if (boardConfig == null)
            throw new ArgumentException($"Board '{boardId}' not found", nameof(boardId));

        if (channel < 1 || channel > boardConfig.ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel), $"Channel must be between 1 and {boardConfig.ChannelCount}");

        if (!_relayBoards.TryGetValue(boardId, out var board) || !board.IsConnected)
        {
            _logger.LogWarning("Cannot control relay - board '{BoardId}' not connected", boardId);
            return false;
        }

        if (_channelStates.TryGetValue((boardId, channel), out var state) && state.OnDelayTimer != null)
        {
            state.CancelOnTimer();
            state.IsActive = on;
            if (on)
                state.LastActivated = DateTime.UtcNow;
        }

        // Cancel any pending off timer
        if (on)
        {
            CancelOffTimer(boardId, channel);
        }

        var result = board.SetRelay(channel, on);
        if (result)
        {
            _logger.LogInformation("Manual relay test: Board '{BoardId}' channel {Channel} → {State}",
                boardId, channel, on ? "ON" : "OFF");
        }
        else
        {
            _logger.LogWarning("Manual relay test failed: Board '{BoardId}' channel {Channel} → {State}",
                boardId, channel, on ? "ON" : "OFF");
        }

        return result;
    }

    /// <summary>
    /// Sticky manual override for a channel. ON forces the relay on and suspends the
    /// playback auto-logic for that channel; OFF releases back to auto (stays on if a
    /// player is active, otherwise starts the configured off-delay).
    /// </summary>
    public bool SetOverride(string boardId, int channel, bool on)
    {
        var boardConfig = _config.Boards.FirstOrDefault(b => b.BoardId == boardId);
        if (boardConfig == null)
            throw new ArgumentException($"Board '{boardId}' not found", nameof(boardId));
        if (channel < 1 || channel > boardConfig.ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel), $"Channel must be between 1 and {boardConfig.ChannelCount}");

        if (!_channelStates.TryGetValue((boardId, channel), out var state))
            return false;

        // No-op: releasing an override that was never set — nothing to do, avoid a spurious publish.
        if (!on && !state.IsOverridden)
            return true;

        var offDelay = boardConfig.Triggers.FirstOrDefault(t => t.Channel == channel)?.OffDelaySeconds ?? 60;

        lock (_stateLock)
        {
            if (on)
            {
                state.CancelOnTimer();
                CancelOffTimer(boardId, channel);
                state.IsOverridden = true;
                state.IsActive = true;
                state.LastActivated ??= DateTime.UtcNow;
                var board = TryGetOrReconnectBoard(boardId);
                board?.SetRelay(channel, true);
                _logger.LogInformation("Override ON: Board '{BoardId}' channel {Channel} (auto-logic suspended)", boardId, channel);
            }
            else
            {
                state.IsOverridden = false;
                if (state.ActivePlayerCount > 0)
                {
                    // A player is still active — keep it on, ensure relay reflects that.
                    state.IsActive = true;
                    TryGetOrReconnectBoard(boardId)?.SetRelay(channel, true);
                    _logger.LogInformation("Override released: Board '{BoardId}' channel {Channel} → stays ON (active playback)", boardId, channel);
                }
                else if (state.IsActive)
                {
                    if (offDelay <= 0)
                    {
                        state.IsActive = false;
                        TryGetOrReconnectBoard(boardId)?.SetRelay(channel, false);
                    }
                    else
                    {
                        StartOffTimer(boardId, channel, offDelay);
                    }
                    _logger.LogInformation("Override released: Board '{BoardId}' channel {Channel} → returning to auto (off in {Delay}s)", boardId, channel, offDelay);
                }
            }
        }

        RaiseTriggersChanged();
        return true;
    }

    #endregion

    #region Public API - Device Discovery

    /// <summary>
    /// Get list of available FTDI devices (legacy API for backward compatibility).
    /// </summary>
    public List<FtdiDeviceInfo> GetAvailableDevices()
    {
        var devices = _deviceEnumerator.GetFtdiDevices();
        var configured = ConfiguredBoardIds();
        return devices.Select(d => FtdiDeviceInfo.GetPortId(d.UsbPath) is string portId && configured.Contains(portId)
            ? d with { IsPortBased = true }
            : d).ToList();
    }

    private HashSet<string> ConfiguredBoardIds()
    {
        lock (_stateLock)
            return _config.Boards.Select(b => b.BoardId).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Get unified list of all available relay devices (FTDI and HID).
    /// </summary>
    public List<RelayDeviceInfo> GetAllAvailableDevices()
    {
        // Get devices from the enumerator
        var devices = _deviceEnumerator.GetAllDevices();

        // The picker filters by configured ID, including when triggers are disabled.
        var configured = ConfiguredBoardIds();
        return devices.Select(d =>
        {
            if (d.BoardType == RelayBoardType.Ftdi)
            {
                if (FtdiDeviceInfo.GetPortId(d.UsbPath) is string portId && configured.Contains(portId))
                    d = d with { BoardId = portId, IsPathBased = true };
                else if (!d.IsPathBased && d.SerialNumber is string serial && !serial.Contains(':') && configured.Contains(serial))
                    d = d with { BoardId = serial };
            }
            return d with { IsInUse = _relayBoards.ContainsKey(d.BoardId) };
        }).ToList();
    }

    #endregion

    #region Public API - Player Events

    /// <summary>
    /// Called when a player starts playing to a device.
    /// </summary>
    public void OnPlayerStarted(string playerName, string? deviceId)
    {
        if (!_config.Enabled || string.IsNullOrEmpty(deviceId))
            return;

        // Activate EVERY channel that lists this sink (full many-to-many).
        foreach (var boardConfig in _config.Boards)
        {
            if (!_boardStates.ContainsKey(boardConfig.BoardId))
                continue;

            foreach (var trigger in boardConfig.Triggers)
            {
                if (trigger.CustomSinkNames.Any(s =>
                        string.Equals(s, deviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    ActivateTrigger(boardConfig.BoardId, trigger.Channel, playerName, deviceId, trigger.OnDelaySeconds);
                }
            }
        }
    }

    /// <summary>
    /// Called when a player stops playing.
    /// </summary>
    public void OnPlayerStopped(string playerName, string? deviceId, bool pendingOnly = false)
    {
        if (!_config.Enabled || string.IsNullOrEmpty(deviceId))
            return;

        foreach (var boardConfig in _config.Boards)
        {
            if (!_boardStates.ContainsKey(boardConfig.BoardId))
                continue;

            foreach (var trigger in boardConfig.Triggers)
            {
                if (trigger.CustomSinkNames.Any(s =>
                        string.Equals(s, deviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    DeactivateTrigger(boardConfig.BoardId, trigger.Channel, trigger.OffDelaySeconds, playerName, pendingOnly);
                }
            }
        }
    }

    /// <summary>
    /// Called when a custom sink is deleted - unassign any triggers using it.
    /// </summary>
    public void OnSinkDeleted(string sinkName)
    {
        lock (_stateLock)
        {
            var affected = false;

            foreach (var boardConfig in _config.Boards)
            {
                foreach (var trigger in boardConfig.Triggers)
                {
                    var removed = trigger.CustomSinkNames
                        .RemoveAll(s => string.Equals(s, sinkName, StringComparison.OrdinalIgnoreCase));
                    if (removed == 0)
                        continue;

                    affected = true;
                    _logger.LogInformation("Removed sink '{SinkName}' from trigger {BoardId}/{Channel} (deleted)",
                        sinkName, boardConfig.BoardId, trigger.Channel);

                    PrunePendingPlayers(boardConfig.BoardId, trigger);
                    // Only turn the channel off when no sinks remain on it.
                    if (trigger.CustomSinkNames.Count == 0)
                    {
                        CancelOffTimer(boardConfig.BoardId, trigger.Channel);
                        if (_relayBoards.TryGetValue(boardConfig.BoardId, out var board))
                        {
                            board.SetRelay(trigger.Channel, false);
                        }
                        if (_channelStates.TryGetValue((boardConfig.BoardId, trigger.Channel), out var state))
                        {
                            state.IsActive = false;
                            state.Players.Clear();
                        }
                    }
                }
            }

            if (affected)
            {
                SaveConfiguration();
            }
        }
    }

    #endregion

    #region Private Methods - Board Connection

    private bool ConnectBoard(string boardId, bool applyStartupBehavior = true)
    {
        lock (_stateLock)
        {
            // Save existing state before disposing (for reconnect scenarios)
            int? previousState = null;
            if (_relayBoards.TryGetValue(boardId, out var existingBoard))
            {
                previousState = existingBoard.CurrentState;
                existingBoard.Dispose();
                _relayBoards.Remove(boardId);
            }

            var boardConfig = _config.Boards.FirstOrDefault(b => b.BoardId == boardId);
            if (boardConfig == null)
            {
                _logger.LogWarning("Board config for '{BoardId}' not found", boardId);
                return false;
            }

            // Initialize channel states for this board
            for (int i = 1; i <= 16; i++)
            {
                var state = _channelStates.GetOrAdd((boardId, i), _ => new TriggerChannelState());
                if (state.OnDelayTimer != null)
                {
                    state.CancelOnTimer();
                    state.Players.Clear();
                }
            }

            // Determine board type from ID if not set
            var boardType = boardConfig.BoardType;
            if (boardType == RelayBoardType.Unknown)
            {
                if (boardId.StartsWith("HID:", StringComparison.OrdinalIgnoreCase))
                    boardType = RelayBoardType.UsbHid;
                else if (boardId.StartsWith("MODBUS:", StringComparison.OrdinalIgnoreCase))
                    boardType = RelayBoardType.Modbus;
                else if (boardId.StartsWith("VIRTUAL:", StringComparison.OrdinalIgnoreCase))
                    boardType = RelayBoardType.Virtual;
                else if (boardId.StartsWith("GPIO:", StringComparison.OrdinalIgnoreCase))
                    boardType = RelayBoardType.Gpio;
                else
                    boardType = RelayBoardType.Ftdi;
            }

            // Check if the factory can create this board type
            if (!_boardFactory.CanCreate(boardId, boardType))
            {
                _boardStates[boardId] = TriggerFeatureState.Error;
                _boardErrors[boardId] = $"Cannot create {boardType} board - required library not available.";
                _logger.LogWarning("Cannot create {BoardType} board '{BoardId}' - library not available", boardType, boardId);
                return false;
            }

            // Create the board using the factory
            if (boardType == RelayBoardType.Gpio && GpioSettings.Validate(boardConfig.Gpio) is string error)
            {
                _boardStates[boardId] = TriggerFeatureState.Error;
                _boardErrors[boardId] = error;
                return false;
            }
            var board = _boardFactory.CreateBoard(boardId, boardType, boardConfig.Gpio);

            // Connect to the board
            bool connected;

            string? connectionError = null;

            if (boardId.StartsWith("HID:", StringComparison.OrdinalIgnoreCase))
            {
                // HID boards always use path-based identification (hash of device path)
                var pathHash = boardId.Substring(4);
                if (board is HidRelayBoard hidBoard)
                {
                    connected = hidBoard.OpenByPathHash(pathHash, out connectionError);
                }
                else
                {
                    _logger.LogWarning("Board '{BoardId}' is HID type but factory didn't create HidRelayBoard", boardId);
                    connected = board.Open();
                }
            }
            else if (boardId.StartsWith("USB:", StringComparison.OrdinalIgnoreCase))
            {
                // USB port-based board - open first available
                connected = board.Open();
            }
            else if (boardId.StartsWith("MODBUS:", StringComparison.OrdinalIgnoreCase))
            {
                var modbusId = boardId.Substring(7);
                // Check if it's a USB path hash (8 hex chars) or a port name (/dev/ttyUSB0)
                var isHashId = modbusId.Length == 8 && modbusId.All(c => char.IsAsciiHexDigit(c));

                if (isHashId && board is ModbusRelayBoard modbusBoard)
                {
                    // Hash-based identification - find by USB port path
                    connected = modbusBoard.OpenByUsbPathHash(modbusId);
                }
                else
                {
                    // Legacy port-name based identification
                    connected = board.OpenBySerial(boardId);
                }
            }
            else if (boardId.StartsWith("LCUS:", StringComparison.OrdinalIgnoreCase))
            {
                var lcusId = boardId.Substring(5);
                // Check if it's a USB path hash (8 hex chars) or a port name (/dev/ttyUSB0)
                var isHashId = lcusId.Length == 8 && lcusId.All(c => char.IsAsciiHexDigit(c));

                if (isHashId && board is LcusRelayBoard lcusBoard)
                {
                    // Hash-based identification - find by USB port path
                    connected = lcusBoard.OpenByUsbPathHash(lcusId);
                }
                else
                {
                    // Legacy port-name based identification
                    connected = board.OpenBySerial(boardId);
                }
            }
            else if (boardId.StartsWith(FtdiDeviceInfo.SerialPrefix, StringComparison.Ordinal))
            {
                // libftdi opens the first match. Never guess if the serial is now duplicated.
                var device = _deviceEnumerator.GetFtdiDevices().FirstOrDefault(d => d.GetBoardId() == boardId);
                if (FtdiDeviceInfo.GetPortId(device?.UsbPath) is string portId && _config.Boards.Any(b => b.BoardId == portId))
                    device = null;
                connected = device?.SerialNumber is string serial && board.OpenBySerial(serial);
                if (device == null)
                    connectionError = "FTDI serial not found or no longer unique. Check connected boards and saved ports.";
            }
            else if (boardId.StartsWith("FTDI:", StringComparison.OrdinalIgnoreCase))
            {
                // FTDI path-based identification (hash of USB bus/port path)
                var pathHash = boardId.Substring(5);
                if (board is FtdiRelayBoard ftdiBoard)
                {
                    connected = ftdiBoard.OpenByPathHash(pathHash);
                }
                else
                {
                    _logger.LogWarning("Board '{BoardId}' is FTDI type but factory didn't create FtdiRelayBoard", boardId);
                    connected = board.Open();
                }
            }
            else if (boardType == RelayBoardType.Gpio)
            {
                connected = board.Open();
                connectionError = (board as GpioRelayBoard)?.Error;
            }
            else if (boardId.StartsWith("VIRTUAL:", StringComparison.OrdinalIgnoreCase))
            {
                connected = board.Open();
            }
            else
            {
                // FTDI with serial number (raw serial as ID)
                var serial = GetSerialFromBoardId(boardId);
                connected = string.IsNullOrEmpty(serial) ? board.Open() : board.OpenBySerial(serial);
            }

            if (connected)
            {
                _relayBoards[boardId] = board;
                _boardStates[boardId] = TriggerFeatureState.Connected;
                _boardErrors[boardId] = null;

                // Update board type if it was Unknown
                if (boardConfig.BoardType == RelayBoardType.Unknown)
                {
                    boardConfig.BoardType = boardType;
                    SaveConfiguration();
                }

                // Update channel count if it was auto-detected and different from config
                if (board.ChannelCount != boardConfig.ChannelCount && board.ChannelCount > 0)
                {
                    _logger.LogInformation("Board '{BoardId}' reports {Detected} channels, config had {Config}",
                        boardId, board.ChannelCount, boardConfig.ChannelCount);
                    boardConfig.ChannelCount = board.ChannelCount;
                    SaveConfiguration();
                }

                // Apply startup behavior or restore previous state
                if (applyStartupBehavior)
                {
                    ApplyStartupBehavior(board, boardConfig);
                }
                else if (previousState.HasValue)
                {
                    RestorePreviousState(board, boardConfig, previousState.Value);
                }
                else
                {
                    _logger.LogInformation("Board '{BoardId}': Skipping startup behavior (manual reconnect, no previous state)", boardId);
                }

                _logger.LogInformation(
                    "Board connected: '{BoardId}' ({BoardType}, {Channels} channels, serial: {Serial})",
                    boardId, boardType, board.ChannelCount, board.SerialNumber ?? "none");
                return true;
            }
            else
            {
                _boardStates[boardId] = TriggerFeatureState.Disconnected;
                // Use detailed error from connection attempt if available
                _boardErrors[boardId] = connectionError ?? $"Failed to connect to {boardType} relay board. Check USB connection.";
                board.Dispose();
                _logger.LogWarning("Failed to connect to {BoardType} relay board '{BoardId}': {Error}",
                    boardType, boardId, connectionError ?? "Unknown error");
                return false;
            }
        }
    }

    /// <summary>
    /// Extract the serial number from a board ID.
    /// Handles HID:serial, USB:path, and MODBUS:port formats.
    /// </summary>
    private static string? GetSerialFromBoardId(string boardId)
    {
        if (boardId.StartsWith("HID:", StringComparison.OrdinalIgnoreCase))
            return boardId.Substring(4);
        if (boardId.StartsWith("USB:", StringComparison.OrdinalIgnoreCase))
            return null; // Port-based, no serial
        if (boardId.StartsWith("MODBUS:", StringComparison.OrdinalIgnoreCase))
            return boardId; // Modbus uses the full ID including port path
        return boardId; // Assume the ID is the serial itself (FTDI)
    }

    /// <summary>
    /// Restore previous relay state on manual reconnect.
    /// </summary>
    private void RestorePreviousState(IRelayBoard board, TriggerBoardConfiguration config, int previousState)
    {
        for (int i = 1; i <= config.ChannelCount; i++)
        {
            bool wasOn = (previousState & (1 << (i - 1))) != 0;
            board.SetRelay(i, wasOn);
        }
        _logger.LogInformation("Board '{BoardId}': Restored previous relay state 0x{State:X2} (manual reconnect)", config.BoardId, previousState);
    }

    /// <summary>
    /// Apply the configured startup behavior to a newly connected relay board.
    /// </summary>
    private void ApplyStartupBehavior(IRelayBoard board, TriggerBoardConfiguration config)
    {
        // Log hardware state before applying startup behavior (FTDI boards only)
        LogHardwareState(board, config.BoardId, config.ChannelCount, "before startup behavior");

        switch (config.StartupBehavior)
        {
            case RelayStartupBehavior.AllOff:
                board.AllOff();
                _logger.LogInformation("Startup behavior: Board '{BoardId}' all {Count} relays → OFF",
                    config.BoardId, config.ChannelCount);
                break;

            case RelayStartupBehavior.AllOn:
                for (int i = 1; i <= config.ChannelCount; i++)
                {
                    board.SetRelay(i, true);
                }
                _logger.LogInformation("Startup behavior: Board '{BoardId}' all {Count} relays → ON",
                    config.BoardId, config.ChannelCount);
                break;

            case RelayStartupBehavior.NoChange:
                _logger.LogInformation("Startup behavior: Board '{BoardId}' relay state preserved",
                    config.BoardId);
                break;
        }

        // Log hardware state after applying startup behavior
        LogHardwareState(board, config.BoardId, config.ChannelCount, "after startup behavior");
    }

    /// <summary>
    /// Apply the configured shutdown behavior when the service is stopping.
    /// </summary>
    private void ApplyShutdownBehavior(IRelayBoard board, TriggerBoardConfiguration config)
    {
        // Log hardware state before applying shutdown behavior
        LogHardwareState(board, config.BoardId, config.ChannelCount, "before shutdown behavior");

        switch (config.ShutdownBehavior)
        {
            case RelayStartupBehavior.AllOff:
                board.AllOff();
                _logger.LogInformation("Shutdown behavior: Board '{BoardId}' all {Count} relays → OFF",
                    config.BoardId, config.ChannelCount);
                break;

            case RelayStartupBehavior.AllOn:
                for (int i = 1; i <= config.ChannelCount; i++)
                {
                    board.SetRelay(i, true);
                }
                _logger.LogInformation("Shutdown behavior: Board '{BoardId}' all {Count} relays → ON",
                    config.BoardId, config.ChannelCount);
                break;

            case RelayStartupBehavior.NoChange:
                _logger.LogInformation("Shutdown behavior: Board '{BoardId}' relay state preserved",
                    config.BoardId);
                break;
        }

        // Log hardware state after applying shutdown behavior
        LogHardwareState(board, config.BoardId, config.ChannelCount, "after shutdown behavior");
    }

    /// <summary>
    /// Log the actual hardware state of a relay board (if supported).
    /// </summary>
    private void LogHardwareState(IRelayBoard board, string boardId, int channelCount, string context)
    {
        byte? hardwareState = board.ReadHardwareState();
        if (hardwareState.HasValue)
        {
            string activeRelays = FormatActiveRelays(hardwareState.Value, channelCount);
            _logger.LogInformation(
                "Board '{BoardId}': Hardware state {Context}: 0x{State:X2} ({ActiveRelays})",
                boardId, context, hardwareState.Value, activeRelays);
        }
        // If null, hardware read not supported or failed - already logged by the board
    }

    /// <summary>
    /// Format active relay channels as a human-readable string.
    /// </summary>
    private static string FormatActiveRelays(byte state, int channelCount)
    {
        if (state == 0)
            return "none active";

        var active = new List<string>();
        for (int i = 0; i < channelCount && i < 8; i++)
        {
            if ((state & (1 << i)) != 0)
                active.Add($"CH{i + 1}");
        }
        return string.Join(", ", active);
    }

    #endregion

    #region Private Methods - Trigger Activation

    /// <summary>
    /// Gets a relay board, attempting reconnection if disconnected.
    /// Returns the board if connected/reconnected, null otherwise.
    /// </summary>
    private IRelayBoard? TryGetOrReconnectBoard(string boardId)
    {
        // Fast path: board already connected
        if (_relayBoards.TryGetValue(boardId, out var board) && board.IsConnected)
            return board;

        // Check if board is configured but disconnected
        if (_boardStates.TryGetValue(boardId, out var state) && state == TriggerFeatureState.Disconnected)
        {
            _logger.LogInformation("Attempting lazy reconnection for board '{BoardId}'", boardId);

            if (ConnectBoard(boardId, applyStartupBehavior: false))
            {
                _logger.LogInformation("Lazy reconnection successful for board '{BoardId}'", boardId);

                // Notify via SignalR
                _ = _hubContext?.Clients.All.SendAsync("TriggerBoardReconnected", new
                {
                    boardId,
                    message = $"Relay board {boardId} reconnected"
                });

                _relayBoards.TryGetValue(boardId, out board);
                return board;
            }

            _logger.LogDebug("Lazy reconnection failed for board '{BoardId}'", boardId);
        }

        return null;
    }

    private void PrunePendingPlayers(string boardId, TriggerConfiguration trigger)
    {
        if (!_channelStates.TryGetValue((boardId, trigger.Channel), out var state) || state.OnDelayTimer == null)
            return;

        foreach (var (player, sink) in state.Players)
        {
            if (!trigger.CustomSinkNames.Contains(sink, StringComparer.OrdinalIgnoreCase))
                state.Players.Remove(player);
        }
        if (state.ActivePlayerCount == 0)
            state.CancelOnTimer();
    }

    private void ActivateTrigger(string boardId, int channel, string playerName, string deviceId, double onDelaySeconds)
    {
        lock (_stateLock)
        {
            if (!_channelStates.TryGetValue((boardId, channel), out var state))
                return;

            // Cancel any pending off timer
            CancelOffTimer(boardId, channel);

            state.Players[playerName] = deviceId;
            if (state.OnDelayTimer != null)
                return;

            if (!state.IsActive && onDelaySeconds > 0)
            {
                var board = TryGetOrReconnectBoard(boardId);
                if (board == null)
                    return;

                var timer = new Timer(onDelaySeconds * 1000) { AutoReset = false };
                timer.Elapsed += (_, _) =>
                {
                    lock (_stateLock)
                    {
                        // Dispose cannot retract an elapsed event already queued on the thread pool.
                        if (state.OnDelayTimer != timer)
                            return;
                        state.CancelOnTimer();
                        if (!board.IsConnected || state.ActivePlayerCount == 0 || state.IsOverridden)
                            return;
                        state.IsActive = board.SetRelay(channel, true);
                        if (state.IsActive)
                            state.LastActivated = DateTime.UtcNow;
                    }
                    RaiseTriggersChanged();
                };
                state.OnDelayTimer = timer;
                timer.Start();
                return;
            }

            state.LastActivated = DateTime.UtcNow;
            if (!state.IsActive)
            {
                state.IsActive = true;
                var board = TryGetOrReconnectBoard(boardId);
                if (board != null)
                {
                    var success = board.SetRelay(channel, true);
                    _logger.LogInformation(
                        "Relay activated: Board '{BoardId}' channel {Channel} → ON (player '{Player}' started){Result}",
                        boardId, channel, playerName, success ? "" : " [FAILED]");
                }
            }
            else
            {
                _logger.LogDebug(
                    "Relay already active: Board '{BoardId}' channel {Channel} (player '{Player}' joined, {Count} active players)",
                    boardId, channel, playerName, state.ActivePlayerCount);
            }
        }
        RaiseTriggersChanged();
    }

    private void DeactivateTrigger(string boardId, int channel, int offDelaySeconds, string playerName, bool pendingOnly)
    {
        if (!_channelStates.TryGetValue((boardId, channel), out var state))
            return;

        lock (_stateLock)
        {
            if (pendingOnly && state.OnDelayTimer == null)
                return;
            state.Players.Remove(playerName);
            if (state.ActivePlayerCount == 0)
                state.CancelOnTimer();

            _logger.LogDebug(
                "Player stopped: '{Player}' on board '{BoardId}' channel {Channel} ({Count} players remaining)",
                playerName, boardId, channel, state.ActivePlayerCount);

            // Only start off delay if no players are active
            if (state.IsOverridden)
            {
                // Manual override holds the relay on; auto-off is suspended until released.
            }
            else if (state.ActivePlayerCount == 0 && state.IsActive)
            {
                if (offDelaySeconds <= 0)
                {
                    // Immediate off
                    state.IsActive = false;
                    var board = TryGetOrReconnectBoard(boardId);
                    if (board != null)
                    {
                        var success = board.SetRelay(channel, false);
                        _logger.LogInformation(
                            "Relay deactivated: Board '{BoardId}' channel {Channel} → OFF (no active players){Result}",
                            boardId, channel, success ? "" : " [FAILED]");
                    }
                }
                else
                {
                    // Start off delay timer
                    StartOffTimer(boardId, channel, offDelaySeconds);
                    _logger.LogInformation(
                        "Relay off scheduled: Board '{BoardId}' channel {Channel} will turn OFF in {Delay}s",
                        boardId, channel, offDelaySeconds);
                }
            }
        }
        RaiseTriggersChanged();
    }

    private void StartOffTimer(string boardId, int channel, int delaySeconds)
    {
        if (!_channelStates.TryGetValue((boardId, channel), out var state))
            return;

        CancelOffTimer(boardId, channel);

        var timer = new Timer(delaySeconds * 1000);
        timer.AutoReset = false;
        timer.Elapsed += (_, _) => OnOffTimerElapsed(boardId, channel);
        state.OffDelayTimer = timer;
        timer.Start();
    }

    private void CancelOffTimer(string boardId, int channel)
    {
        if (_channelStates.TryGetValue((boardId, channel), out var state) && state.OffDelayTimer != null)
        {
            state.OffDelayTimer.Stop();
            state.OffDelayTimer.Dispose();
            state.OffDelayTimer = null;
        }
    }

    private void OnOffTimerElapsed(string boardId, int channel)
    {
        if (!_channelStates.TryGetValue((boardId, channel), out var state))
            return;

        lock (_stateLock)
        {
            if (state.IsOverridden)
                return;   // override holds the relay on

            // Check if still should turn off (no new players started)
            if (state.ActivePlayerCount == 0 && state.IsActive)
            {
                state.IsActive = false;
                state.OffDelayTimer = null;
                var board = TryGetOrReconnectBoard(boardId);
                if (board != null)
                {
                    var success = board.SetRelay(channel, false);
                    _logger.LogInformation(
                        "Relay deactivated: Board '{BoardId}' channel {Channel} → OFF (delay timer expired){Result}",
                        boardId, channel, success ? "" : " [FAILED]");
                }
            }
            else if (state.ActivePlayerCount > 0)
            {
                _logger.LogDebug(
                    "Relay off cancelled: Board '{BoardId}' channel {Channel} still has {Count} active players",
                    boardId, channel, state.ActivePlayerCount);
            }
        }
        RaiseTriggersChanged();
    }

    #endregion

    #region Private Methods - Configuration

    private TriggerFeatureConfiguration LoadConfiguration()
    {
        lock (_stateLock)
        {
            if (!File.Exists(_configPath))
            {
                _logger.LogDebug("Trigger config not found at {Path}, using defaults", _configPath);
                return new TriggerFeatureConfiguration();
            }

            try
            {
                var yaml = File.ReadAllText(_configPath);
                if (string.IsNullOrWhiteSpace(yaml))
                    return new TriggerFeatureConfiguration();

#pragma warning disable CS0618 // Obsolete properties are for migration only
                var config = _deserializer.Deserialize<TriggerFeatureConfiguration>(yaml);
#pragma warning restore CS0618

                if (config == null)
                    return new TriggerFeatureConfiguration();

                // Migrate from legacy single-board format if needed
                if (config.NeedsMigration)
                {
                    _logger.LogInformation("Migrating trigger config from single-board to multi-board format");
                    config.MigrateFromLegacy();
                    SaveConfigurationInternal(config);
                }

                _logger.LogDebug("Loaded trigger configuration: enabled={Enabled}, {BoardCount} boards",
                    config.Enabled, config.Boards.Count);

                return config;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load trigger configuration from {Path}", _configPath);
                return new TriggerFeatureConfiguration();
            }
        }
    }

    private void SaveConfiguration()
    {
        SaveConfigurationInternal(_config);
    }

    private void SaveConfigurationInternal(TriggerFeatureConfiguration config)
    {
        lock (_stateLock)
        {
            try
            {
                // Clean up unconfigured triggers before saving
                foreach (var board in config.Boards)
                {
                    board.Triggers = board.Triggers
                        .Where(t => (t.CustomSinkNames?.Count ?? 0) > 0 ||
                                    !string.IsNullOrEmpty(t.ZoneName) ||
                                    t.OffDelaySeconds != 60 || t.OnDelaySeconds != 0)
                        .ToList();
                }

                var yaml = _serializer.Serialize(config);
                File.WriteAllText(_configPath, yaml);
                _logger.LogDebug("Saved trigger configuration");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save trigger configuration to {Path}", _configPath);
            }
        }
    }

    #endregion

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        await ShutdownAsync(CancellationToken.None);
        GC.SuppressFinalize(this);
    }
}
