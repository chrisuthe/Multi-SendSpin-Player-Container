# Multi-Room Audio Controller

<!-- VERSION_INFO_START -->
## Latest Release: 5.3.0



### Highlights
- **Hi-res formats reach Music Assistant** — Players advertise the rates and bit depths their DAC can really do, so the per-player format dropdown offers the full list instead of one locked option, and 24-bit audio stops being truncated to 16-bit (#280)
- **Output delay follows the Sendspin spec** — The delay control is now the spec's Output Delay (0-5000ms). Check any zone you had a delay set on after upgrading (#290)
- **Silent sound cards recover on their own** — Cards that accept audio while playing nothing are suspended and resumed once at startup, which clears the fault (#281)

### Added
- Players now advertise everything their DAC can actually do. The list is built from the sound card's probed capabilities - flac entries first, then pcm, then opus, best quality first - instead of the single entry that used to go out. Music Assistant builds its per-player format dropdown from whatever a player advertises, so a one-element list left you with a one-option dropdown and no way to ask for anything else from either side. The **Advertised Format** selector is no longer hidden behind `ENABLE_ADVANCED_FORMATS`, and its options come from the selected device plus "Auto (device native)" (#280)
- Remap sinks name themselves. Picking a master device and channel mapping prefills both the sink name and the description - `Creative_X_Fi_Analog_Surround_7_1_fl_fr` / "Creative X-Fi Analog Surround 7.1 Front Left Front Right" - instead of leaving PulseAudio to invent "Remapped <card>". Both fields keep regenerating until you type in them, in the main UI and the onboarding wizard alike (#282)
- Identical sound cards are now tellable apart. Where two cards or devices share a description, the Sound Cards list, the player device dropdowns, the remap master picker and the wizard's device lists append the ALSA card number - "Creative X-Fi Analog Surround 7.1 (card 1)" vs "... (card 4)". Devices with unique names are unchanged (#282)

### Fixed
- Hi-res playback is no longer silently truncated to 16-bit. Advertised flac entries left their bit depth unset and the SDK reads a missing depth as 16, so `bit_depth: 16` went out even for a 96kHz/24-bit stream. Every flac and pcm entry now carries an explicit depth taken from the DAC, and players default to 24-bit wherever the card supports it. The advertised rate stays at 48kHz because buffer memory scales with it, so the fix costs LAN bandwidth but no RAM and nobody has to opt in (#280)
- An output delay set from Home Assistant now survives a restart. Changing a zone's delay over MQTT applied to the running player but was never written to `players.yaml`, so it silently reverted to the old value the next time the add-on started - on an entity Home Assistant presents as configuration. Delays are now saved by whichever path sets them, so the web UI and Home Assistant behave the same
- Players no longer send an out-of-spec delay to the server. The **Delay Offset** box ran the opposite way to the Sendspin spec - a positive offset meant "play later" and was negated on the way out, so it left as a negative `output_delay_ms`, which the spec does not allow (the range is 0-5000). The knob is now the spec's own **Output Delay**: how much delay your amp or powered speakers add after the zone's output, with playback scheduled that much earlier to absorb it. Out-of-range values are now rejected outright rather than being quietly clamped after the API reported success
- A rejected delay no longer outlives the player. Setting an offset saved the raw number you sent while the running player used a clamped one, so an out-of-range value could sit in `players.yaml` and load back on the next restart having never been the value in use
- Sound cards that come up silent now recover on their own. Some cards - notably the Creative X-Fi Titanium - accept audio and report themselves as playing while nothing reaches the speakers, until the sink is suspended and resumed by hand. Each sound card's sink is now suspended and resumed once when the add-on starts, which clears it. If a card ever goes silent again, restarting the add-on cycles it. The underlying fault is a kernel bug, not an add-on one; if the workaround causes trouble, turn off the new **Reset Audio Sinks on Startup** option (#281)
- The onboarding wizard sees pre-existing custom sinks again. It read `/api/sinks` as a bare array when the endpoint returns `{ sinks, count }`, so the list silently came back empty. Step 4 now offers sinks created before the wizard ran as player targets, and stops offering the hardware devices those sinks already consume as master or slave
- Custom sink descriptions keep their spaces. They used to reach Home Assistant with underscores ("Front_Left_Front_Right") because PulseAudio's proplist parser rejected the unquoted value; quoting it twice gets it through intact. A description of only quote characters also no longer fails sink creation outright (#282)

[View full changelog](https://github.com/chrisuthe/Multi-SendSpin-Player-Container/blob/main/multiroom-audio/CHANGELOG.md)
<!-- VERSION_INFO_END -->

---

Manage Sendspin audio players for Music Assistant. Create whole-home audio with
USB DACs connected to your Home Assistant server.

## Overview

This add-on creates Sendspin players that appear in Music Assistant as available
audio endpoints. Each player outputs to a different audio device, enabling
multi-room audio from a single server.

## How It Works

1. Connect USB audio devices (DACs) to your Home Assistant server
2. Create a player for each device in this add-on
3. Players automatically register with Music Assistant via Sendspin protocol
4. Control playback from Music Assistant's interface

## Installation

1. Add this repository to your Home Assistant add-on store
2. Install the "Multi-Room Audio Controller" add-on
3. Start the add-on
4. Access the web interface via the sidebar or ingress

## Configuration

### Options

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `log_level` | string | `info` | Logging verbosity (debug, info, warning, error) |
| `reset_sinks` | bool | `true` | Suspend and resume each sound card's sink when the add-on starts. Works around a kernel bug where a card accepts audio but plays nothing until it is cycled (#281). A card that goes silent later is cycled again by restarting the add-on. Turn off only if it causes trouble |

### Example Configuration

```yaml
log_level: info
reset_sinks: true
```

## Audio Device Setup

### Accessing USB DACs

The add-on detects USB audio devices through Home Assistant's PulseAudio service.

### Device Selection

When creating a player:

1. Open the add-on web interface
2. Click "Add Player"
3. Select your audio device from the dropdown
4. Look for the PulseAudio output description or your saved alias

### Troubleshooting Audio

If devices are not appearing:

1. Check that USB devices are properly connected
2. Verify devices appear in HA's audio settings
3. Restart the add-on to refresh device detection
4. Check add-on logs for audio errors

### Split a multichannel card into stereo sinks

In **Custom Sinks** or the setup wizard, open the remap form and select a multichannel master device. Quick setup lists the complete stereo pairs in its channel map. Uncheck any pairs you don't need, then choose **Create selected pairs**. Pairs already set up are skipped. If a pair fails, retry it without recreating the others.

## Usage

### Audio format

Click **Audio format** on a player to change its preferred stream format, then **Save Changes**. The player restarts. The card shows the incoming format during playback and the preferred format when idle. PulseAudio may resample before output.

Players without a saved preference (including legacy `all`) now prefer PCM at the best detected bit depth and highest supported rate up to 192 kHz. Saved explicit choices are unchanged.

Remap sinks use the hardware card's detected rates and bit depths, even through another remap. The stream stays stereo. If the master is missing, cannot be probed or forms a loop, the player defaults to 48 kHz. Combine sinks also default to 48 kHz because their outputs may support different rates.

With the default 30-second buffer, each player uses about **11.5 MB at 48 kHz**, **23 MB at 96 kHz** or **46 MB at 192 kHz** for audio buffering. Higher rates also need more bandwidth. For a Raspberry Pi or Wi-Fi, select **FLAC 48 kHz** if available. The lower rate saves memory; FLAC reduces network traffic.

### Creating Players

1. Access the web interface (via HA sidebar or ingress)
2. Click "Add Player"
3. Configure:
   - **Name**: Descriptive name (e.g., "Kitchen Speakers")
   - **Device**: Select audio output device
   - **Server IP** (optional): Music Assistant server IP for manual discovery
4. Click "Create"

### Managing Players

- **Start/Stop**: Toggle player state
- **Volume**: Adjust via slider
- **Output Delay**: How much delay your amp or powered speakers add after the zone's output (0-5000ms). Playback is scheduled that much earlier so it lands in sync.
- **Delete**: Remove player

### Integration with Music Assistant

SendSpin.SDK 10.1.0 requires **Music Assistant 2.10.7 or later** (aiosendspin 10.0.0+).
If you update the add-on first, players show a handshake error and retry every minute.
They reconnect automatically after Music Assistant upgrades. On a trusted LAN, Music Assistant automatically approves
guest playback. Traffic is encrypted, but guest mode does not authenticate either peer.

**Upgrading from SDK 9:** Music Assistant sees each player as new. Reapply its settings
and group memberships and update automations referencing Music Assistant's old Home
Assistant entities. This add-on's MQTT discovery IDs are unchanged. Back up `players.yaml`
and the private `sendspin/` directory together. Renaming a player keeps its key; deleting
it removes its key and pairing records.

Players automatically appear in Music Assistant within 30-60 seconds of starting.
No additional configuration is required.

If a player does not appear:
1. Verify the player is running (green status indicator)
2. Restart Music Assistant
3. Check that both add-ons are on the same network

### Sharing a line-in with Music Assistant

1. Connect a line-level source (use a phono preamp if needed). Select a sound
   card profile with an input, such as analog stereo duplex, if none is listed.
2. Expand **Line-in sources** below the players. Name the source, choose the
   PulseAudio input and click **Add line-in**. Leave the server blank for
   discovery or enter a URL such as `ws://music-assistant.local:8927/sendspin`.
3. In Music Assistant **2.10.7 or later**, find the named audio input under
   player settings and start PIN pairing. Enter the temporary PIN shown in
   **Line-in sources** into Music Assistant. If prompted, click **Allow pairing**
   here first. Only pair a server you trust: it can request audio at any time.
4. Select the line-in as the source for a playback player or group. The input
   itself is not a speaker. Version 2.10.7 uses the built-in **Sendspin Source**
   plugin; 2.11.1 includes inputs in Sendspin itself. Leave legacy client
   compatibility enabled in 2.11.1: SDK 10.1 uses the older source messages.

Capture stops when Music Assistant stops requesting audio. If the input is
unplugged, reconnect it and select it again once **Ready** appears. **Delete**
removes the local pairing. Back up `line-ins.yaml` together with the private
`sendspin/` directory. Restrict access to this web interface and its API.

## Network Requirements

Open the web interface from the Home Assistant sidebar or **Open Web UI**.
Supervisor assigns a host port in the range 62000–65500. It can change, so
replace any direct `http://<host>:8096` bookmarks with the Home Assistant
link. No port forwarding is needed; remove any forwarding set up for this
add-on. Standalone Docker still defaults to port 8096.

All player communication uses mDNS for discovery and the Sendspin protocol for
streaming. No additional port configuration is required.

## 12V Trigger Control (Optional)

USB relay boards, local Raspberry Pi GPIO and virtual MQTT boards can switch
amplifiers on and off as playback starts and stops.

### Supported Hardware

**FTDI Relay Boards:**

| Model                         | Channels | Description                       |
|-------------------------------|----------|-----------------------------------|
| **Denkovi DAE-CB/Ro8-USB**    | 8        | Denkovi USB 8 Relay Board         |
| **Denkovi DAE-CB/Ro4-USB**    | 4        | Denkovi USB 4 Relay Board         |
| **Generic FTDI**              | 8        | Standard 8-channel FTDI relay     |

These boards use the FT245RL chip with synchronous bitbang mode (0x04).

**Notes:**

- The Denkovi 4-channel board uses different pin mappings internally (odd pins D1, D3, D5, D7). When adding an FTDI board in the UI, select the correct model to ensure proper relay control.
- **Multiple FTDI boards:** Connect all boards before adding them. New boards with a unique serial reconnect even if the USB path changes, including after a VM restart. Missing or duplicate serials use the USB port instead. If a serial later becomes ambiguous, the serial-based board won't reconnect until the conflict is resolved.
- **Existing FTDI setups:** Boards saved as `FTDI:<hash>` keep their port and channel assignments. To switch to serial identification, note the assignments, remove the board, then add it again and restore the assignments.

**USB HID Relay Boards:**

- DCT Tech / ucreatefun USB relay boards (1, 2, 4, or 8 channels)
- Any USB HID relay with VID 0x16C0, PID 0x05DF
- Channel count is auto-detected from product name (e.g., "USBRelay8")

**Modbus/Serial Relay Boards (CH340/CH341):**

- Sainsmart 16-channel USB relay boards
- Any CH340/CH341-based Modbus ASCII relay board (4, 8, or 16 channels)
- VID 0x1A86, PID 0x7523
- Channel count must be configured manually (cannot be auto-detected)
- Appears as `/dev/ttyUSB*` on Linux, `COM*` on Windows

**LCUS/Serial Relay Boards (CH340/CH341):**

- The add-on probes the serial device to distinguish LCUS from Modbus and detects 1–8 LCUS channels.

### Setup (Docker)

For standalone Docker deployments, enable USB passthrough in your `docker-compose.yml`:

```yaml
services:
  multiroom-audio:
    devices:
      # Required for FTDI and USB HID relay boards
      - /dev/bus/usb:/dev/bus/usb
      # Required for CH340/Modbus relay boards (serial port)
      - /dev/ttyUSB0:/dev/ttyUSB0
    cap_add:
      # Optional: Only needed if ftdi_sio kernel driver claims your FTDI device
      # Not required for USB HID or CH340 boards
      - SYS_RAWIO
```

**Alternative: Pass through specific devices only:**

```yaml
    devices:
      # For USB HID relay boards (find your hidraw device with 'ls /dev/hidraw*')
      - /dev/hidraw0:/dev/hidraw0
      - /dev/hidraw1:/dev/hidraw1
      # For specific USB device (find path with 'lsusb')
      - /dev/bus/usb/001/002:/dev/bus/usb/001/002
      # For CH340/Modbus relay boards
      - /dev/ttyUSB0:/dev/ttyUSB0
```

> **Important:** For HID relay boards, keep the same device number on both sides of the mapping (e.g., `/dev/hidraw0:/dev/hidraw0`, not `/dev/hidraw0:/dev/hidraw3`). The hidraw numbers may change after a host reboot—check `ls /dev/hidraw*` and update your configuration if needed.

### Setup (Home Assistant OS)

USB relay boards should work automatically when connected via USB. If not
detected:
1. Ensure the USB device is visible in Home Assistant's hardware settings
2. Restart the add-on after connecting the relay board
3. For CH340/Modbus boards, check that the serial port appears in hardware settings

### Local GPIO (Raspberry Pi)

The add-on uses `gpio: true` to request GPIO access where available.
Leave protection enabled. The app skips unreadable chips and identifies
the header by label, including RP1 on Pi 5. In standalone Docker, use `gpiodetect` and pass the matching
`--device /dev/gpiochipN` instead. Physical GPIO operation is unverified.

Choose **Add Local GPIO** in 12V Triggers. Enter distinct BCM line numbers
in channel order (e.g. `17,27`) and select the module's active level. Use
a 3.3 V compatible interface, never 12 V directly on a pin. Test without
the amplifier connected. Outputs open OFF, including for **No Change**.
Use hardware bias to keep relays off during boot and after line release.

### Trigger Configuration

1. Open Settings > 12V Triggers in the web interface
2. Enable the trigger feature
3. Click "Add Relay Board" and select your detected board
4. Assign relay channels to custom sinks
5. Set **On Delay** (0–3600 seconds, fractions allowed, default 0) and **Off Delay** (whole seconds after playback stops).
6. Optionally set a zone name for each channel (e.g., "Living Room Amp")

To avoid amplifier pops, assign the same sinks to both relays. Set **On Delay** to **0 s** for amplifier power and **1.5 s** for the speakers. If playback stops before the delay expires, the speakers stay disconnected. Resuming during the off-delay keeps the relay on without another wait.

### Startup/Shutdown Behavior

Each relay board can be configured with startup and shutdown behaviors:

| Behavior | Description |
| -------- | ----------- |
| **All Off** (default) | Turn all relays OFF - safest option, amplifiers start powered down |
| **All On** | Turn all relays ON - useful if you want amplifiers always powered |
| **No Change** | Preserve current relay state - hardware maintains its state |

These settings control what happens when the service starts (or board reconnects) and
when the service stops gracefully. The default "All Off" prevents amplifiers from
unexpectedly powering on after a restart.

### Multiple Boards

You can configure multiple relay boards simultaneously. Each board maintains its
own channel assignments. Boards are identified by:
- **Serial number** - New FTDI boards with a unique serial
- **USB port path** - Other USB boards and existing port-based FTDI setups

## Known Limitations

1. **Sendspin only**: This add-on only supports Music Assistant via Sendspin protocol
2. **PulseAudio on HAOS**: Device names differ from standalone Docker deployments
3. **Permissions**: Requires `full_access` for proper audio device access
4. **FTDI relay boards**: Requires USB passthrough and SYS_RAWIO capability in Docker

## Support

- [GitHub Issues](https://github.com/chrisuthe/Multi-SendSpin-Player-Container/issues)
- [Documentation](https://github.com/chrisuthe/Multi-SendSpin-Player-Container)

## About

This add-on was created using AI-assisted development (Claude by Anthropic).
See the project README for more details.

## Credits

- Icon: [Music note icons created by Freepik - Flaticon](https://www.flaticon.com/free-icons/music-note)
