using System.Diagnostics;
using System.Text.RegularExpressions;

namespace MultiRoomAudio.Utilities;

/// <summary>
/// Runs PulseAudio (pactl) commands for loading/unloading audio modules.
/// Provides secure command execution to prevent shell injection attacks.
/// </summary>
public partial class PaModuleRunner : IPaModuleRunner
{
    private readonly ILogger<PaModuleRunner> _logger;

    /// <summary>
    /// Pattern for valid PulseAudio sink/module names.
    /// Matches alphanumeric names with dots, hyphens, and underscores.
    /// </summary>
    [GeneratedRegex(@"^[a-zA-Z0-9_\-\.]+$", RegexOptions.Compiled)]
    private static partial Regex ValidNamePattern();

    /// <summary>
    /// Characters that are dangerous in shell commands and must be rejected.
    /// </summary>
    private static readonly char[] DangerousChars =
        [';', '&', '|', '$', '`', '(', ')', '{', '}', '[', ']', '<', '>', '!', '\\', '"', '\'', '\n', '\r', '\0'];

    public PaModuleRunner(ILogger<PaModuleRunner> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Validates a sink/module name to prevent command injection.
    /// </summary>
    /// <param name="name">The name to validate.</param>
    /// <param name="errorMessage">Error message if validation fails.</param>
    /// <returns>True if the name is safe to use.</returns>
    public static bool ValidateName(string? name, out string? errorMessage)
    {
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(name))
        {
            errorMessage = "Name cannot be empty.";
            return false;
        }

        // Check for dangerous shell metacharacters
        if (name.IndexOfAny(DangerousChars) >= 0)
        {
            errorMessage = "Name contains invalid characters.";
            return false;
        }

        // Check maximum length
        if (name.Length > 200)
        {
            errorMessage = "Name exceeds maximum length of 200 characters.";
            return false;
        }

        // Validate against whitelist pattern
        if (!ValidNamePattern().IsMatch(name))
        {
            errorMessage = $"Name '{name}' does not match expected format (alphanumeric, dots, hyphens, underscores only).";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Strips characters that would break out of the quoting applied by
    /// <see cref="BuildDescriptionArg"/>, or that PulseAudio cannot carry in a
    /// property value at all.
    /// </summary>
    internal static string SanitizeDescription(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return description;

        return description
            .Replace("\\", "")      // Escape character - would consume the following char
            .Replace("\"", "")      // Would terminate the outer (modargs) quoting
            .Replace("'", "")       // Would terminate the inner (proplist) quoting
            .Replace("\n", " ")     // Proplist values are single-line
            .Replace("\r", "")      // Remove carriage returns
            .Replace("\0", "")      // Remove null chars
            .Trim();
    }

    /// <summary>
    /// Builds the <c>sink_properties</c> argument that sets <c>device.description</c>.
    /// </summary>
    /// <remarks>
    /// The value needs two levels of quoting to survive with spaces intact: pactl's module
    /// argument parser strips the outer double quotes, then PulseAudio's proplist parser
    /// strips the inner single quotes. A single level of either quote, or backslash-escaped
    /// spaces, fails with "Module initialization failed" - which is what the old
    /// space-to-underscore substitution was working around
    /// (https://gitlab.freedesktop.org/pulseaudio/pulseaudio/-/issues/615).
    /// Verified against PulseAudio 16.1, the version shipped in the container image.
    /// </remarks>
    internal static string BuildDescriptionArg(string description)
    {
        var safeDesc = SanitizeDescription(description);
        return $"sink_properties=\"device.description='{safeDesc}'\"";
    }

    /// <summary>
    /// Load module-combine-sink to merge multiple audio outputs.
    /// </summary>
    /// <param name="sinkName">Unique name for the new combined sink.</param>
    /// <param name="slaves">List of slave sink names to combine.</param>
    /// <param name="description">Optional human-readable description.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Module index on success, null on failure.</returns>
    public async Task<int?> LoadCombineSinkAsync(
        string sinkName,
        IEnumerable<string> slaves,
        string? description = null,
        CancellationToken cancellationToken = default)
    {
        // Validate sink name
        if (!ValidateName(sinkName, out var error))
        {
            _logger.LogWarning("Invalid sink name rejected: {Error}", error);
            throw new ArgumentException(error, nameof(sinkName));
        }

        // Validate all slave names
        var slaveList = slaves.ToList();
        if (slaveList.Count < 2)
        {
            throw new ArgumentException("At least 2 slave sinks are required.", nameof(slaves));
        }

        foreach (var slave in slaveList)
        {
            if (!ValidateName(slave, out error))
            {
                throw new ArgumentException($"Invalid slave sink name: {error}", nameof(slaves));
            }
        }

        // Build module arguments
        var args = new List<string>
        {
            "load-module",
            "module-combine-sink",
            $"sink_name={sinkName}",
            $"slaves={string.Join(",", slaveList)}"
        };

        // Add description if provided
        if (!string.IsNullOrWhiteSpace(description))
        {
            args.Add(BuildDescriptionArg(description));
        }

        _logger.LogInformation("Loading combine-sink '{SinkName}' with {SlaveCount} slaves. Args: {Args}",
            sinkName, slaveList.Count, string.Join(" | ", args));

        var result = await RunPactlAsync(args.ToArray(), cancellationToken);

        if (result.ExitCode != 0)
        {
            _logger.LogError("Failed to load combine-sink '{SinkName}': {Error}", sinkName, result.Error);
            return null;
        }

        // Parse module index from output
        if (int.TryParse(result.Output.Trim(), out var moduleIndex))
        {
            _logger.LogInformation("Successfully loaded combine-sink '{SinkName}' with module index {Index}", sinkName, moduleIndex);
            return moduleIndex;
        }

        _logger.LogWarning("Loaded combine-sink '{SinkName}' but could not parse module index from: {Output}", sinkName, result.Output);
        return null;
    }

    /// <summary>
    /// Load module-remap-sink to extract/remap channels from a multi-channel device.
    /// </summary>
    /// <param name="sinkName">Unique name for the new remapped sink.</param>
    /// <param name="masterSink">Master sink to extract channels from.</param>
    /// <param name="channels">Number of output channels.</param>
    /// <param name="channelMap">Output channel map (e.g., "front-left,front-right").</param>
    /// <param name="masterChannelMap">Source channel map from master.</param>
    /// <param name="remix">Whether to enable remixing.</param>
    /// <param name="description">Optional human-readable description.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Module index on success, null on failure.</returns>
    public async Task<int?> LoadRemapSinkAsync(
        string sinkName,
        string masterSink,
        int channels,
        string channelMap,
        string masterChannelMap,
        bool remix = false,
        string? description = null,
        CancellationToken cancellationToken = default)
    {
        // Validate sink name
        if (!ValidateName(sinkName, out var error))
        {
            _logger.LogWarning("Invalid sink name rejected: {Error}", error);
            throw new ArgumentException(error, nameof(sinkName));
        }

        // Validate master sink name
        if (!ValidateName(masterSink, out error))
        {
            throw new ArgumentException($"Invalid master sink name: {error}", nameof(masterSink));
        }

        // Validate channels
        if (channels < 1 || channels > 8)
        {
            throw new ArgumentException("Channels must be between 1 and 8.", nameof(channels));
        }

        // Validate channel maps (basic validation - PulseAudio will do full validation)
        if (string.IsNullOrWhiteSpace(channelMap))
        {
            throw new ArgumentException("Channel map is required.", nameof(channelMap));
        }

        if (string.IsNullOrWhiteSpace(masterChannelMap))
        {
            throw new ArgumentException("Master channel map is required.", nameof(masterChannelMap));
        }

        var args = BuildRemapArgs(sinkName, masterSink, channels, channelMap, masterChannelMap, remix);

        // Add description if provided
        if (!string.IsNullOrWhiteSpace(description))
        {
            args.Add(BuildDescriptionArg(description));
        }

        _logger.LogInformation("Loading remap-sink '{SinkName}' from master '{Master}' with {Channels} channels. Args: {Args}",
            sinkName, masterSink, channels, string.Join(" | ", args));

        var result = await RunPactlAsync(args.ToArray(), cancellationToken);

        if (result.ExitCode != 0)
        {
            _logger.LogError("Failed to load remap-sink '{SinkName}': {Error}", sinkName, result.Error);
            return null;
        }

        // Parse module index from output
        if (int.TryParse(result.Output.Trim(), out var moduleIndex))
        {
            _logger.LogInformation("Successfully loaded remap-sink '{SinkName}' with module index {Index}", sinkName, moduleIndex);
            return moduleIndex;
        }

        _logger.LogWarning("Loaded remap-sink '{SinkName}' but could not parse module index from: {Output}", sinkName, result.Output);
        return null;
    }

    internal static List<string> BuildRemapArgs(
        string sinkName, string masterSink, int channels, string channelMap, string masterChannelMap, bool remix) =>
        [
            "load-module",
            "module-remap-sink",
            $"sink_name={sinkName}",
            $"master={masterSink}",
            $"channels={channels}",
            $"channel_map={channelMap}",
            $"master_channel_map={masterChannelMap}",
            $"remix={remix.ToString().ToLowerInvariant()}"
        ];

    /// <summary>
    /// Unload a PulseAudio module by its index.
    /// </summary>
    /// <param name="moduleIndex">The module index to unload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if successfully unloaded.</returns>
    public async Task<bool> UnloadModuleAsync(int moduleIndex, CancellationToken cancellationToken = default)
    {
        if (moduleIndex < 0)
        {
            _logger.LogWarning("Invalid module index: {Index}", moduleIndex);
            return false;
        }

        _logger.LogInformation("Unloading module {Index}", moduleIndex);

        var result = await RunPactlAsync(["unload-module", moduleIndex.ToString()], cancellationToken);

        if (result.ExitCode == 0)
        {
            _logger.LogInformation("Successfully unloaded module {Index}", moduleIndex);
            return true;
        }

        _logger.LogError("Failed to unload module {Index}: {Error}", moduleIndex, result.Error);
        return false;
    }

    /// <summary>
    /// Check if a specific module is currently loaded.
    /// </summary>
    /// <param name="moduleIndex">The module index to check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the module is loaded.</returns>
    public async Task<bool> IsModuleLoadedAsync(int moduleIndex, CancellationToken cancellationToken = default)
    {
        var modules = await ListModulesAsync(cancellationToken);
        return modules.Any(m => m.Index == moduleIndex);
    }

    /// <summary>
    /// List all loaded PulseAudio modules.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of loaded modules.</returns>
    public async Task<IReadOnlyList<PaModule>> ListModulesAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunPactlAsync(["list", "modules", "short"], cancellationToken);

        if (result.ExitCode != 0)
        {
            _logger.LogWarning("Failed to list modules: {Error}", result.Error);
            return [];
        }

        var modules = new List<PaModule>();
        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            // Format: index\tmodule_name\targuments
            var parts = line.Split('\t');
            if (parts.Length >= 2 && int.TryParse(parts[0], out var index))
            {
                var name = parts[1];
                var args = parts.Length >= 3 ? parts[2] : "";
                modules.Add(new PaModule(index, name, args));
            }
        }

        return modules;
    }

    /// <summary>
    /// Load module-mmkbd-evdev to capture HID volume/mute button events from an input device.
    /// This module listens to /dev/input/eventX devices and translates volume/mute key events
    /// to PulseAudio sink volume/mute changes.
    /// </summary>
    /// <param name="inputDevice">Path to input device (e.g., /dev/input/by-id/usb-...-event-if03).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Module index on success, null on failure.</returns>
    public async Task<int?> LoadMmkbdEvdevAsync(
        string inputDevice,
        string sinkName,
        CancellationToken cancellationToken = default)
    {
        // Validate input device path - must be a device path
        if (string.IsNullOrWhiteSpace(inputDevice))
        {
            _logger.LogWarning("Input device path cannot be empty");
            return null;
        }

        // Basic validation - must start with /dev/input
        if (!inputDevice.StartsWith("/dev/input/", StringComparison.Ordinal))
        {
            _logger.LogWarning("Invalid input device path: {Path} (must start with /dev/input/)", inputDevice);
            return null;
        }

        // Check for dangerous characters in device path
        if (inputDevice.IndexOfAny(DangerousChars) >= 0)
        {
            _logger.LogWarning("Input device path contains invalid characters: {Path}", inputDevice);
            return null;
        }

        // Validate sink name
        if (!ValidateName(sinkName, out var sinkError))
        {
            _logger.LogWarning("Invalid sink name for module-mmkbd-evdev: {Error}", sinkError);
            return null;
        }

        // Build module arguments
        var args = new List<string>
        {
            "load-module",
            "module-mmkbd-evdev",
            $"device={inputDevice}",
            $"sink={sinkName}"
        };

        _logger.LogInformation("Loading module-mmkbd-evdev for input device '{Device}' with sink '{Sink}'",
            inputDevice, sinkName);

        var result = await RunPactlAsync(args.ToArray(), cancellationToken);

        if (result.ExitCode != 0)
        {
            _logger.LogError("Failed to load module-mmkbd-evdev for '{Device}': {Error}", inputDevice, result.Error);
            return null;
        }

        // Parse module index from output
        if (int.TryParse(result.Output.Trim(), out var moduleIndex))
        {
            _logger.LogInformation("Successfully loaded module-mmkbd-evdev for '{Device}' with module index {Index}",
                inputDevice, moduleIndex);
            return moduleIndex;
        }

        _logger.LogWarning("Loaded module-mmkbd-evdev for '{Device}' but could not parse module index from: {Output}",
            inputDevice, result.Output);
        return null;
    }

    /// <summary>
    /// Check if a sink with the given name exists in PulseAudio.
    /// </summary>
    /// <param name="sinkName">The sink name to check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the sink exists.</returns>
    public async Task<bool> SinkExistsAsync(string sinkName, CancellationToken cancellationToken = default)
    {
        if (!ValidateName(sinkName, out _))
            return false;

        var result = await RunPactlAsync(["list", "sinks", "short"], cancellationToken);

        if (result.ExitCode != 0)
            return false;

        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var parts = line.Split('\t');
            if (parts.Length >= 2 && parts[1].Equals(sinkName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<(int ExitCode, string Output, string Error)> RunPactlAsync(
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "pactl",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Use ArgumentList for proper escaping - prevents shell injection
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        var argsForLogging = string.Join(" ", arguments);

        try
        {
            process.Start();

            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);

            await Task.WhenAll(outputTask, errorTask);
            await process.WaitForExitAsync(cancellationToken);

            var output = outputTask.Result;
            var error = errorTask.Result;

            _logger.LogDebug("pactl {Args} -> exit {ExitCode}", argsForLogging, process.ExitCode);

            if (!string.IsNullOrWhiteSpace(error) && process.ExitCode != 0)
            {
                _logger.LogDebug("pactl stderr: {Error}", error);
            }

            return (process.ExitCode, output, error);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "pactl command failed: {Args}", argsForLogging);
            return (-1, string.Empty, ex.Message);
        }
    }
}

/// <summary>
/// Represents a loaded PulseAudio module.
/// </summary>
public record PaModule(int Index, string Name, string Arguments);
