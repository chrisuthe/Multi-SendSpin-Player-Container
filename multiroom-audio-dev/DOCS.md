# Multi-Room Audio (Dev)

<!-- VERSION_INFO_START -->
## Development Build: sha-0dea67d

**Current Dev Build Changes** (recent)

- Test suite audit: remove dead E2E tests, run CI on dev, cover relay protocols (#292)
- fix: persist an output delay set over MQTT (#291)
- fix: align player output delay with the spec's 0-5000 range (#290)
- chore: upgrade SendSpin.SDK 9.2.0 -> 9.3.0 (#289)
- Advertise real DAC sample rates and bit depths to Music Assistant (#288)1
- Suspend and resume hardware sinks so silent cards recover (#281) (#287)
- Fix default.pa import losing sink descriptions with spaces (#286)
- Standardize remap sink naming and disambiguate duplicate sound cards (#283)
- chore: upgrade SendSpin.SDK 9.1.0 -> 9.2.0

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

Upgrade Music Assistant to **2.10.7 or later** first. When moving from SDK 9,
reconfigure the new players in Music Assistant and relink automations there.
Local player settings and MQTT entities stay intact.

Use the Home Assistant sidebar or **Open Web UI** instead of a direct
`http://<host>:8096` bookmark. Supervisor assigns a dynamic ingress port;
no port forwarding is needed.

### Options

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `log_level` | string | `info` | Logging verbosity (debug, info, warning, error) |
| `mock_hardware` | bool | `false` | Enable mock audio devices and relay boards for testing without hardware |
| `enable_advanced_formats` | bool | `false` | Deprecated; **Audio format** is always visible. Players default to PCM up to 192 kHz. Choose FLAC 48 kHz to reduce bandwidth and buffer memory. |
| `reset_sinks` | bool | `true` | Suspend and resume each sound card's sink when the add-on starts. Works around a kernel bug where a card accepts audio but plays nothing until it is cycled (#281). A card that goes silent later is cycled again by restarting the add-on. Turn off only if it causes trouble |

## For Stable Release

Use the "Multi-Room Audio Controller" add-on (without "Dev") for stable releases.
