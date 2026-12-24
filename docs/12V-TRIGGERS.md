# 12V Trigger Control

Automatically switch amplifiers with USB relay boards or local Raspberry Pi GPIO.

## Overview

12V triggers are commonly used to signal amplifiers to power on or enter standby. This add-on can control USB relay boards to automate this process—when a player starts streaming, the assigned relay closes (12V on), and when playback stops, the relay opens after a configurable delay.

## Supported Hardware

> **Note:** Only the specific boards listed below have been tested. Other variants from these manufacturers may or may not work.

| Type | VID:PID | Tested Products | Channel Detection |
|------|---------|-----------------|-------------------|
| **USB HID** | `0x16C0:0x05DF` | [NOYITO 8-Channel USB Relay](https://www.amazon.com/dp/B07C3MQPB1) | Auto-detected # of channels from product name |
| **FTDI** | `0x0403:0x6001` | [Denkovi DAE0006K 8-Channel](https://denkovi.com/usb-eight-channel-relay-board-for-automation) | Manual # of channels configuration |
| **Modbus/CH340** | `0x1A86:0x7523` | [Sainsmart 16-Channel](https://www.amazon.com/dp/B0793MZH2B) | Manual # of channels configuration |

### Local GPIO (Raspberry Pi)

Use a relay interface compatible with 3.3 V logic, **not** a relay coil or 12 V
trigger wired directly to a GPIO. Check polarity before connecting the amplifier.
Provide an inactive hardware pull-up (active low) or pull-down (active high) for
boot and when the process releases the lines. Real GPIO hardware has not been tested.

1. On the host, run `gpiodetect` (from `gpiod`). Look for `pinctrl-rp1` on Pi 5
   or `pinctrl-bcm2711` / `pinctrl-bcm2835` on earlier models.
2. In Docker add `--device /dev/gpiochipN`, replacing N with that chip number
   (for example `--device /dev/gpiochip4`). Keep the same number inside the
   container. No `--privileged` flag is needed. The Home Assistant add-on uses
   `gpio: true` for detected GPIO devices with protection enabled. Each chip
   is checked separately; inaccessible chips are skipped and aliases count once.
3. Enable 12V Triggers and click **Add Local GPIO**. Enter up to 16 distinct BCM
   line numbers (0–27), not connector positions. `17,27,22` maps channel 1 to
   GPIO17, channel 2 to GPIO27 and channel 3 to GPIO22. Avoid reserved or busy
   lines, including the HAT ID pins (0 and 1). Select **Low** if ground activates
   the module, otherwise **High**. All channels share this setting.
4. Test with the amplifier disconnected, then assign sinks as for USB boards.
   To change wiring or polarity, remove and re-add the board.

Each output is requested inactive, never switched to output and then corrected.
**All On** is applied after all lines open. **No Change** leaves the initial OFF
state alone: GPIO cannot recover the previous process's output latch. Shutdown
actions run before release; the kernel and hardware determine levels after release.
For a board error, check the chip mapping, permissions and line consumers with
`gpioinfo`, then reconnect.

### USB HID Relay Boards

- Most common and easiest to set up
- 1, 2, 4, or 8 channel variants available
- Channel count auto-detected from device name (e.g., "USBRelay4")
- No drivers required on Linux
- **Docker note:** Requires both `/dev/bus/usb` (for device discovery) AND `/dev/hidraw*` (for device control)—see [Docker Setup](#docker-setup)

### FTDI Relay Boards

- Uses FT245RL chip in synchronous bitbang mode
- Requires `libftdi1` library (links against `libusb-1.0`)
- May need `SYS_RAWIO` capability if kernel driver claims device
- Supports Denkovi DAE-CB/Ro8-USB (8ch) and DAE-CB/Ro4-USB (4ch), plus generic 8-channel boards
- **Note:** Denkovi 4-channel boards use non-sequential pin mapping (D1, D3, D5, D7)

### Modbus/CH340 Relay Boards

- Serial-based using Modbus ASCII protocol
- Appears as `/dev/ttyUSB*` on Linux
- 4, 8, or 16 channel variants available
- Channel count must be configured manually

### LCUS/CH340 Relay Boards

LCUS boards use the same serial device mapping as Modbus boards. The add-on
probes the protocol and detects 1–8 LCUS channels automatically.

## Docker Setup

### USB HID Boards

USB HID relay boards require **two** device mappings to work correctly:

1. **`/dev/bus/usb`** — Required for device discovery (finding connected boards)
2. **`/dev/hidraw*`** — Required for device control (actually operating the relays)

```yaml
services:
  multiroom-audio:
    devices:
      - /dev/bus/usb:/dev/bus/usb    # Required: device discovery
      - /dev/hidraw0:/dev/hidraw0    # Required: relay control
      - /dev/hidraw1:/dev/hidraw1    # Add one line per HID relay board
```

> **Why both?** The USB bus lets us enumerate and identify relay boards by their USB port location. But Linux exposes HID device control through the `/dev/hidraw*` interface, not through `/dev/bus/usb`. Without the hidraw mapping, boards appear in the UI but can't actually be controlled.

#### Finding Your hidraw Devices

```bash
# List all hidraw devices
ls -la /dev/hidraw*

# Find which hidraw corresponds to your relay board (VID 16c0, PID 05df)
for dev in /dev/hidraw*; do
  info=$(udevadm info -a "$dev" 2>/dev/null | grep -E 'ATTRS\{idVendor\}|ATTRS\{idProduct\}' | head -2)
  if echo "$info" | grep -q '16c0' && echo "$info" | grep -q '05df'; then
    echo "Relay board found at: $dev"
  fi
done
```

#### Hidraw Numbers Can Change After Reboot

The `/dev/hidraw*` numbers are assigned dynamically based on device enumeration order. They typically remain stable across reboots **as long as the same HID devices are present**. However, if you add or remove any HID device (keyboard, mouse, another relay board, etc.), the numbers may shift.

When this happens:

1. The board will show as "Disconnected" in the UI with an error message
2. **Check the application logs** — they will tell you exactly which hidraw device the board now uses
3. Update your `compose.yml` with the new device mapping
4. Restart the container

Example log message when a board is found but can't be opened:

```text
HID relay board found but cannot open: USBRelay4 at /sys/.../hidraw/hidraw2.
Add '- /dev/hidraw2:/dev/hidraw2' to your compose.yml devices section.
```

> **Important:** Always keep the same device number on both sides of the mapping (e.g., `/dev/hidraw2:/dev/hidraw2`, not `/dev/hidraw2:/dev/hidraw0`). The internal board identification uses a hash of the USB port path, not the hidraw number, so changing physical USB ports will require reconfiguring the board in the UI.

### FTDI Boards

```yaml
services:
  multiroom-audio:
    devices:
      - /dev/bus/usb:/dev/bus/usb
    cap_add:
      - SYS_RAWIO  # Only if ftdi_sio kernel driver claims device
```

### Modbus/CH340 Boards

```yaml
services:
  multiroom-audio:
    devices:
      - /dev/ttyUSB0:/dev/ttyUSB0
```

Find your serial port:

```bash
dmesg | grep ttyUSB
# or
ls /dev/ttyUSB*
```

#### Multiple Boards

All board types support multiple devices:

| Board Type | Multi-Board | Notes |
|------------|-------------|-------|
| **USB HID** | ✅ Tested | Uses USB port path hash for identification |
| **FTDI** | ✅ Tested | Unique serial when available, otherwise USB port path hash |
| **Modbus/CH340** | ✅ Works | Uses USB port path hash for identification |

If you have multiple CH340-based boards, use `/dev/serial/by-path/` for stable identification. The `/dev/ttyUSB*` names can swap between reboots.

```bash
# Find stable paths for your devices
ls -la /dev/serial/by-path/
```

Example output:

```text
pci-0000:00:14.0-usb-0:2.1:1.0-port0 -> ../../ttyUSB0
pci-0000:00:14.0-usb-0:2.2:1.0-port0 -> ../../ttyUSB1
```

Use these paths in your compose file:

```yaml
services:
  multiroom-audio:
    devices:
      - /dev/serial/by-path/pci-0000:00:14.0-usb-0:2.1:1.0-port0:/dev/ttyUSB0
      - /dev/serial/by-path/pci-0000:00:14.0-usb-0:2.2:1.0-port0:/dev/ttyUSB1
```

This ensures each physical USB port always maps to the same `/dev/ttyUSB*` device inside the container.

## Home Assistant OS Setup

USB relay boards should work automatically when connected. If not detected:

1. Verify the device appears in Home Assistant's hardware settings
2. Restart the add-on after connecting the board
3. For Modbus boards, ensure the serial port is visible in hardware settings

## Configuration

### Enable Triggers

1. Open **Settings** > **12V Triggers** in the web interface
2. Toggle **Enable 12V Triggers**

### Add a Relay Board

1. Click **Add Relay Board**
2. Select your detected board from the dropdown
3. For boards without auto-detection, configure the channel count

### Assign Channels

Each relay channel can be assigned to a custom sink (audio device):

1. Expand the board configuration
2. For each channel, select the sink that should trigger it
3. Set an optional **Zone Name** (e.g., "Living Room Amp")
4. Set **On Delay** (0–3600 seconds, fractions allowed). The default of 0 turns the relay on immediately.
5. Set **Off Delay** (whole seconds to wait after the last player stops).

To avoid amplifier pops, assign the same sinks to two channels. Set the amplifier power relay to **0 s** on-delay and the speaker relay to **1.5 s**. The first player powers the amplifier immediately. The speakers connect only if playback continues for 1.5 seconds.

Stopping all playback cancels a pending turn-on. Resuming during the off-delay keeps the relay on without another wait. Override and test buttons act immediately. The channel API uses `onDelaySeconds` (for example, `1.5`); `triggers.yaml` stores `on_delay_seconds`.

### Startup/Shutdown Behavior

Each board can be configured with power-on and power-off behavior:

| Behavior | Description |
|----------|-------------|
| **All Off** (default) | Turn all relays OFF—safest, amps start powered down |
| **All On** | Turn all relays ON—useful if amps should always be powered |
| **No Change** | Preserve current relay state |

## Board Identification

Boards are identified using stable identifiers that persist across reboots:

| Board Type | ID Format | Example | Stability |
| ---------- | --------- | ------- | --------- |
| **USB HID** | `HID:<hash>` | `HID:CA88BCAC` | Stable if board stays in same USB port |
| **FTDI serial** | `FTDISN:<hex>` | `FTDISN:4151303249525348` | Stable across USB port changes |
| **FTDI port** | `FTDI:<hash>` | `FTDI:7B9E3D1A` | Stable if board stays in same USB port |
| **Modbus** | `MODBUS:<hash>` | `MODBUS:7F3A2B1C` | Stable if board stays in same USB port |

### How Board Identification Works

New FTDI boards use a unique serial when available. Existing port-based configurations keep their IDs and channel assignments. Connect all boards before setup so duplicate serials can be detected.

For missing or duplicate FTDI serials and other port-based boards, the ID comes from a hash of the **USB port path** (e.g., `1-3.2` for bus 1, port 3, hub port 2):

- **Same USB port = same board ID** — You can unplug and replug the board and it will reconnect automatically
- **Different USB port = different board ID** — Moving a board to a different USB port will make it appear as a new board in the UI

### Note for HID Boards (Docker)

For HID boards in Docker, the hidraw number (e.g., `/dev/hidraw2`) can change without affecting board identification—you just need to update the Docker device mapping. The board ID remains the same because it's based on the USB port path, not the hidraw number.

## Troubleshooting

### Board Not Detected

**USB HID:**

```bash
# Check if device is connected
lsusb | grep 16c0
# Should show: 16c0:05df Van Ooijen Technische Informatica

# Check hidraw devices
ls -la /dev/hidraw*
```

**FTDI:**

```bash
lsusb | grep 0403
# Should show: 0403:6001 Future Technology Devices International
```

**Modbus/CH340:**

```bash
lsusb | grep 1a86
# Should show: 1a86:7523 QinHeng Electronics CH340 serial converter

dmesg | grep ttyUSB
# Should show: ch341-uart converter now attached to ttyUSB0
```

### HID Board Shows "Disconnected" (Docker)

If your HID relay board appears in the UI but shows as disconnected with an error, this usually means the hidraw device mapping is missing or outdated.

**Check the logs first** — The application will tell you exactly what to do:

```text
HID relay board found but cannot open: USBRelay4 at /sys/.../hidraw/hidraw2.
Add '- /dev/hidraw2:/dev/hidraw2' to your compose.yml devices section.
```

**Common causes:**

1. **Missing hidraw mapping** — You have `/dev/bus/usb` but forgot the `/dev/hidraw*` mapping
2. **Hidraw number changed** — A HID device was added/removed since you configured the container
3. **Wrong hidraw number** — The mapping exists but points to the wrong device

**Solution:**

1. Check the logs to find the correct hidraw device
2. Update your `compose.yml` with the correct mapping
3. Restart the container

### Relay Not Responding

1. **Test manually** using the Test button in the UI
2. **Check permissions** — ensure container has access to device
3. **Review logs** for error messages
4. **Verify wiring** — relay boards typically need separate power supply

### Multiple Boards with Same Serial

Some boards (especially HID) have identical or no serial numbers. Use USB port path for identification:

1. Note which physical USB port the board is connected to
2. The path (e.g., `USB:1-2.3`) remains stable if you don't move the board

## API Reference

See [CLAUDE.md](../CLAUDE.md) for full API documentation. Key endpoints:

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/triggers` | Get status and all boards |
| PUT | `/api/triggers/enabled` | Enable/disable feature |
| GET | `/api/triggers/devices/all` | List detected relay devices |
| POST | `/api/triggers/boards` | Add a relay board |
| POST | `/api/triggers/boards/{boardId}/{channel}/test` | Test relay |

## Testing Without Hardware

Set environment variable `MOCK_HARDWARE=true` to enable simulated relay boards for development and testing. See [MOCK_HARDWARE.md](MOCK_HARDWARE.md) for configuration options.
