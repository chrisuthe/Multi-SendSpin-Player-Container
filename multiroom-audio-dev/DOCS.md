# Multi-Room Audio (Dev)

<!-- VERSION_INFO_START -->
## Development Build: sha-dcfdb7c

**Current Dev Build Changes** (recent)

- feat!: migrate to SendSpin.SDK 10.1 with persistent player identities (#318)
- feat: create the stereo remap sinks for a multichannel card in one step (#319)
- feat: default to PCM up to 192 kHz and surface the audio format setting (#315)
- feat: add per-channel on-delay to 12V triggers (#316)
- test: cover the UI helpers and remap forms in CI (#317)
- fix: stop the HAOS add-on claiming port 8096 (#312)
- feat: identify FTDI relay boards by serial number (#314)
- fix: keep trigger off-delay values readable (#311)
- fix: keep mono remap sinks on their selected channels (#310)
- chore: move to .NET 11 and update dependencies (#313)

> WARNING: This is a development build. For stable releases, use the stable add-on.
<!-- VERSION_INFO_END -->

---

## Warning

Development builds:
- May contain bugs or incomplete features
- Could have breaking changes between builds
- Are not recommended for production use

## Installation

This add-on is automatically updated whenever code is pushed to the `dev` branch.
The version number (sha-XXXXXXX) indicates the commit it was built from.

## Reporting Issues

When reporting issues with dev builds, please include:
- The commit SHA (visible in the add-on info)
- Steps to reproduce the issue
- Expected vs actual behavior

## Configuration

### Options

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `log_level` | string | `info` | Logging verbosity (debug, info, warning, error) |
| `mock_hardware` | bool | `false` | Enable mock audio devices and relay boards for testing without hardware |
| `enable_advanced_formats` | bool | `false` | Show format selection UI (players default to flac-48000 regardless) |
| `reset_sinks` | bool | `true` | Suspend and resume each sound card's sink when the add-on starts. Works around a kernel bug where a card accepts audio but plays nothing until it is cycled (#281). A card that goes silent later is cycled again by restarting the add-on. Turn off only if it causes trouble |

## For Stable Release

Use the "Multi-Room Audio Controller" add-on (without "Dev") for stable releases.
