# Changelog

## [Unreleased]

### Upgrading
- **Upgrade Music Assistant first.** SendSpin.SDK 10.1.0 requires **Music Assistant 2.10.7 or later**. If you update the players first, they'll show a handshake error and retry every minute until the server is ready (#318)
- **Music Assistant will see your players as new once.** Reapply player settings and group memberships there, and relink automations that use the old Music Assistant entities. Your local player settings and this add-on's MQTT entities stay intact. Back up `players.yaml` and the private `sendspin/` directory together to keep the new identities (#318)
- **Replace direct Home Assistant bookmarks to `:8096`.** Home Assistant now assigns the web port, leaving 8096 free for other apps. The sidebar link and **Open Web UI** still work. Standalone Docker still defaults to 8096 (#312)
- **Check memory and network use.** Players without a saved format (or set to legacy `all`) now use stereo PCM at the best detected rate up to 192 kHz. With a 30-second buffer, that's about **46 MB per player at 192 kHz** instead of **11.5 MB at 48 kHz**, plus more network traffic. Click **Audio format** on the player card and choose **FLAC 48 kHz** if available to reduce both. Explicit choices are preserved (#315)
- **Start with the volume low.** The same slider setting can sound louder than in 5.2.2–5.3.0 (about 9 dB louder at 50%). It's the level you previously heard after a pause or skip (#309)

### Added
- **Line-in sources** lets you share a PulseAudio input with Music Assistant. Pair the input by PIN with a trusted server, then select it for a player or group. Existing players still use guest playback. On Music Assistant 2.11.1, keep legacy client compatibility enabled. Not yet tested with a physical line-in (#322)
- **Add Local GPIO** in **12V Triggers** lets Raspberry Pi users configure active-high or active-low relay outputs. Not yet tested on real Raspberry Pi hardware (#321)
- Set **On Delay** separately for each relay, including fractions of a second, so the amplifier can power up before the speakers connect (#316)
- Create all available stereo pairs on a multichannel card at once from **Custom Sinks** or the setup wizard. Pairs already mapped on that card are skipped (#319)
- Playback logs break down the time from stream start to the first buffered samples. **Diagnostics only:** the slow start after idle reported in #279 is not fixed (#320)

### Fixed
- Volume stays steady after a pause, stop or track skip. You no longer need to nudge Music Assistant's slider to correct it. Thanks to @bytewarrior for the fix (#305, #309)
- Mono remaps created in the UI no longer play through unselected channels on the same card. Existing UI remaps are corrected on load (#310)
- Off-delay values stay readable in **12V Triggers** even with many sinks assigned (#311)
- Newly added FTDI relay boards with unique serial numbers reconnect after a USB port change. Existing port-based assignments stay put, and boards with missing or duplicate serials still use the port (#314)

### Changed
- Stereo remaps use the underlying card's detected rates and bit depths. Combined outputs and devices without a reliable probe default to 48 kHz (#315)
- Automated checks now cover UI helpers and remap routing in both the main interface and the setup wizard (#317)
- Docker and Home Assistant images now run on .NET 11 and Ubuntu 26.04 (#313)

## [5.3.0] - Output Delay Spec, Hi-Res Formats & Silent Card Recovery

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

### Changed
- **After upgrading, check any zone you had set a delay on.** Delays are migrated automatically: a zone set to play *earlier* keeps its timing exactly, since that is what the spec's output delay expresses. A zone set to play *later* has no equivalent under the spec and returns to no delay - if you were using one to hold a zone back, that zone was compensating for something the sync system should be handling, and is worth re-checking now
- **After upgrading, existing custom sinks are renamed in Home Assistant and Music Assistant.** Sinks reload from `custom-sinks.yaml` on restart and now register their stored description verbatim, so underscores become spaces and `_and_` becomes `&`. Sink names, players and configuration are untouched - only the display name changes, and you may need to fix up entity names on the Home Assistant side
- Audio sync correction now runs entirely inside the Sendspin SDK (upgraded to 9.3.0). The add-on used to run a second corrector of its own alongside the SDK's, so two loops chased the same timing error and the add-on's one pulled playback speed up to 20x harder than the Sendspin spec allows. Correction is now a single loop that stays inside the spec's +/-0.5% limit, escalating to a one-shot snap past ~5ms of error. Expect steadier multi-room alignment and fewer correction artifacts
- Existing format preferences in `players.yaml` keep working untouched. A preference may now carry a bit depth (`flac-96000-24`) and a missing one is resolved from the device, while the new `"auto"` means the device's native best. The onboarding wizard is deliberately unchanged - players it creates get the default anchor, and format stays an advanced setting you change afterwards (#280)
- Dependency updates: System.IO.Ports 10.0.11, Microsoft.AspNetCore.SignalR 1.2.12, Microsoft.AspNetCore.OpenApi 8.0.30 and Microsoft.Extensions.Diagnostics.HealthChecks 10.0.11 (#275, #276, #277, #278)
- Players now tell the server how much audio they can really hold. They used to advertise a flat 32MB - roughly 16 minutes of compressed audio, far past anything the add-on actually buffers - which licensed the server to queue audio the player would only discard unplayed, and could fill the buffer until the SDK began dropping samples. Capacity is now derived from the real decoded buffer. If you have lowered **Buffer Seconds** below 30 the advertised figure is still slightly generous, but far closer than before (#272)

## [5.2.2] - Volume Curve, MQTT Volume & Trigger Fixes

Rolls up everything since 5.2.0 (the 5.2.1 combine-sink fix was never tagged).

### Highlights
- **Perceptual volume** — Player volume now follows a cubic taper instead of linear amplitude, so the slider matches how loudness is actually heard. Any given percentage is quieter than before, so raise your players once after upgrading (#263)
- **Quieter MQTT** — Unchanged retained topics are no longer republished on every state change, cutting the message storm Home Assistant sees (#256)
- **Multi-sink relay triggers** — A single relay trigger can drive more than one zone (#250)

### Added
- Cubic `VolumeCurve` applied to player gain across all volume paths — UI/API, startup, HID buttons, and server-initiated changes (#263)
- Retained-payload cache that suppresses byte-identical MQTT republishes, cleared on every reconnect so a restarted broker is re-primed in full (#256)
- Multiple custom sinks per relay trigger, with a chip-based picker in the main UI and onboarding wizard; legacy single-sink config migrates automatically (#250)
- Player State advertised as an enum with the full state set so Home Assistant offers the values in automation triggers (#249)

### Fixed
- Combine sinks built from custom remap sinks now reload correctly after an add-on restart. Startup loading is ordered by actual sink dependencies (topological sort) instead of a fixed combine-then-remap order (#247)
- Stopped sink migration from treating references to other custom sinks as missing hardware, removing a misleading "slave sink not found" warning on startup (#247)
- A cleared off-delay box no longer fails a trigger save — the delay falls back to its last saved value instead of serializing as `null` and taking the sink assignment down with it in a 400 (#250)
- UI trigger saves no longer clear a channel's zone name (#271)
- Benign one-time startup sample discard is no longer reported as a buffer overflow; the ERROR is gated on the SDK's overrun count actually advancing (#233)

### Changed
- Home Assistant discovery consolidated into device-based payloads; player and container diagnostic entities register but are disabled by default to reduce recorder workload, while controls (State, Delay Offset, Restart) stay enabled (#257, #249)
- `enabled_by_default` emitted as a JSON boolean rather than a string

## [5.2.0] - Home Assistant MQTT Bridge & Amp Override Controls

### Highlights
- **Home Assistant MQTT Bridge** — Players and amp zones auto-register in Home Assistant via MQTT discovery, with live state publishing, command handling, and container availability via Last Will & Testament. Enable and configure through the new MQTT add-on options or environment variables.
- **Virtual Relay Boards & Sticky Amp Overrides** — Create virtual relay boards and manually override amp power (sticky on/off) from the Triggers UI or via Home Assistant, independent of player activity.
- **SendSpin SDK 9.1.0** — Upgraded from 7.3.0 with improved multi-room sync
- **Custom Sink Volume Control** — Volume control for combined/remapped custom sinks

### Added
- Home Assistant MQTT discovery config builders for players and amp zones, state payload publishers, and command parsing/handling
- MQTT settings model, config service with env/HAOS override precedence, and `GET/PUT` MQTT settings API endpoint
- MQTT options in both the stable and dev HAOS add-on config (`mqtt_enabled`, `mqtt_host`, `mqtt_port`, `mqtt_username`, `mqtt_password`, `mqtt_tls`)
- Container availability signal published over MQTT (online/offline via LWT)
- Virtual relay board type with factory/connect wiring
- Sticky amp override: trigger override endpoint, `TriggerResponse.IsOverridden`, and `TriggersChanged` event
- Virtual board and amp override controls in the Triggers UI
- Custom sink volume control (#220)
- `PlayersChanged` event raised alongside SignalR broadcasts to keep MQTT state in sync
- Timer/player sync test project wired into CI

### Fixed
- Unique MQTT client ID to stop a broker takeover/reconnect loop (#239)
- Disambiguate identical USB DACs that share a device key (#223)
- Only clamp hardware volume on player-assigned devices (#219)
- Header title clipping with long translated titles (#212)
- Resolve HAOS MQTT options by snake_case keys
- Publish MQTT container ready state after startup completes
- Guard `MqttService` reconnect with a shutdown flag and replace the reconnect token per disconnect

### Changed
- SendSpin SDK upgraded from 7.3.0 to 9.1.0 (#233)
- Added MQTTnet 5.0.1.1416 dependency
- Migrated the solution to the new `.slnx` format (#213)

### Dependencies
- YamlDotNet 16.3.0 → 17.0.1
- System.IO.Ports 10.0.3 → 10.0.5
- Microsoft.Extensions.Diagnostics.HealthChecks 10.0.3 → 10.0.5
- Microsoft.AspNetCore.OpenApi 8.0.24 → 8.0.25

---

## [5.1.0] - SDK Upgrade, Configurable Buffer & Hybrid Reconnection

### Highlights
- **SendSpin SDK 7.3.0** — NativeAOT support, static delay reporting, reconnect resilience, FLAC 32-bit fix, buffer overrun sync fix, simplified sync deadband, mDNS input sanitization
- **Configurable Audio Buffer** — Global setting (5-30 seconds) with System Settings UI showing per-player memory estimates
- **Hybrid Reconnection** — Lightweight reconnect for ≤60s disconnections keeps audio playing from buffer while WebSocket reconnects
- **Wizard Mono Output** — Remap sink creation now supports mono/stereo toggle

### Added
- `BUFFER_SECONDS` environment variable / HAOS option (5-30s, step 5, default 30s)
- `GET/PUT /api/settings/buffer` endpoint with memory usage estimates per sample rate
- System Settings modal with buffer size slider and per-player memory table
- Settings persistence via `settings.yaml` through ConfigurationService
- Server-pushed sync offset calibration via SyncOffsetApplied event
- ArtworkCleared event to clear stale album art when server signals no artwork
- Static delay (staticDelayMs) reported in all SendPlayerStateAsync calls for GroupSync
- Lightweight reconnect with exponential backoff (1s, 2s, 4s... capped at 15s)
- Full teardown fallback after 60s lightweight reconnect window expires
- DisconnectedAt tracking for reconnect window management
- `.gitattributes` rules for `.conf` and `.pa` files to enforce LF line endings

### Fixed
- TTS buffer overflow causing truncated messages (buffer increased from 8s to 30s)
- Buffer settings fetch paths for HA ingress (changed to relative `./api/` paths)
- PulseAudio config files using CRLF line endings causing "Missing '='" parse errors
- Duplicate HidSharp package reference removed

### Changed
- SendSpin SDK upgraded from 6.3.5 to 7.3.0
- Local audio buffer default increased from 8 seconds to 30 seconds (~11MB per player at 48kHz)
- Buffer capacity now configurable at runtime via System Settings UI

---

## [5.0.1] - Relay Configuration Fix

### Fixed
- Fix "Missing required option 'relay_serial_port'" error preventing add-on startup in Home Assistant
- Remove unused `relay_serial_port` and `relay_devices` add-on options (relay boards are auto-discovered via USB)

### Changed
- Updated documentation to reflect automatic relay board discovery

---

## [5.0.0] - USB Device Management, 12V Triggers & Mobile UI

### Highlights
- **USB Device Hotplug** - Auto-detect USB audio device disconnect/reconnect with grace period for bus glitches
- **Auto-Resume Playback** - Players automatically resume after device reconnection
- **12V Trigger Relay Control** - Control amplifier power via FTDI, USB HID, and Modbus/CH340 relay boards
- **LCUS Relay Board Support** - Added LCUS relay boards alongside existing FTDI, HID, and Modbus boards
- **Mobile-Responsive UI** - Touch-friendly sliders, responsive layout, and Bootstrap Toast notifications
- **USB Audio HID Buttons** - Hardware volume/mute button support for USB audio devices
- **Bluetooth (BlueZ) Support** - Comprehensive card/sink matching for Bluetooth audio devices
- **Player Mute Control** - Bidirectional mute sync with Music Assistant
- **Audio Format Selection** - Per-player audio format configuration (flac-48000 default)
- **SendSpin.SDK 6.1.1** - Major SDK upgrade with improved sync and volume handling

### Added
- USB audio device hotplug detection with grace period for bus glitches
- Auto-resume playback after device reconnection with configurable option
- SignalR notifications for device hotplug events
- 12V trigger relay control for amplifier zones (FTDI, USB HID, Modbus/CH340, LCUS boards)
- Multi-board trigger support with startup/shutdown behavior configuration
- USB audio HID button support for hardware volume/mute controls
- Comprehensive BlueZ (Bluetooth) support across all card/sink matching
- Player mute button with bidirectional Music Assistant sync
- Per-player audio format selection (flac-48000 default for MA compatibility)
- Real-time volume changes while dragging slider
- Mobile-responsive UI improvements with touch-friendly interactions
- Bootstrap Toast notifications replacing inline alerts
- Diagnostics download feature with progress streaming
- Clock sync stats and SDK version in player diagnostics
- Audio hardware clock support for VM-resilient sync timing
- Stats for Nerds enhancements: hero section, timing source, server time
- Server-side log download endpoint
- ALSA capability service for hardware format detection
- Now Playing track info in Player Details modal
- Flexible player names with international character support
- Device metadata for Music Assistant player identification
- Startup progress overlay with disconnection UX and graceful shutdown
- Robust reconnection with mDNS watch and WaitingForServer state
- Mono output mode for remap sinks
- Profile badge in header, Enter-to-save for aliases
- Audio Devices accordion UI with Bluetooth indicators
- Editable alias field for sound cards
- PulseAudio runtime configuration via environment variables
- HAOS add-on options exposed as environment variables
- Anti-oscillation debounce for sync correction
- Latency lock-in to reduce corrections from PulseAudio jitter
- AppArmor profile for improved HAOS security rating
- Identity verification to prevent wrong device after ALSA renumbering
- Off-profile cards shown in device selector
- Lazy reconnection for FTDI relay boards

### Fixed
- Audio crackle/pop at stream start
- Volume not persisting across container restarts
- Boot mute preference not applied at startup
- Device loss detection in pipeline error handler
- Race condition in device reconnection causing duplicate restarts
- Off-profile detection for Intel HDA combined duplex profiles
- Card index mismatch causing wrong device names in UI
- Audio playing on wrong device when USB is unplugged
- Deadlock when USB audio device is unplugged
- Volume delta bug during seek/skip for grouped players
- Startup volume being overwritten by current volume in edit modal
- Mute state not syncing with Music Assistant
- Stats for Nerds blocking at high bitrates (192kHz 24-bit)
- FTDI OpenByPathHash crash with multiple boards
- Mobile slider touch: immediate drag response
- Duplicate toast messages on server reconnection
- Sink description handling for special characters
- Kestrel address override warning at startup
- Various UI fixes: accordion state, alias input, mute button alignment

### Changed
- SendSpin.SDK upgraded from 5.2.0 to 6.1.1
- Renamed "Initial Volume" to "Startup Volume"
- Renamed "Sound Card" to "Audio Device" throughout UI
- Bus path used as primary key for device/card config persistence
- Web UI served before service initialization for faster perceived startup
- Deferred startup orchestration until Kestrel is listening
- Console logs use HH:mm:ss timestamps in standalone Docker mode
- 3-point weighted interpolation for sync correction
- Refactored codebase: extracted utilities, improved thread safety, structured error handling

---

## [4.0.0] - ARM64 Support & Volume Improvements

### Highlights
- **aarch64 (ARM64) Support** - Now works on Home Assistant Green, Raspberry Pi 4/5, and other ARM64 devices
- **SendSpin.SDK 5.2.0** - Major SDK upgrade with improved protocol handling
- **Dual-Volume System** - Separate startup and runtime volume controls for better multi-room sync
- **Volume Preservation** - Volume now persists across track changes
- **Boot Mute Control** - Configure sound cards to start muted or unmuted

### Added
- ARM64 architecture support for HAOS add-on (Home Assistant Green, Raspberry Pi 4/5)
- Automatic page reload when backend version changes (detects upgrades automatically)
- Volume grace period to resolve startup volume sync battles with Music Assistant
- Boot mute preferences for sound cards (persisted to `card-profiles.yaml`)
- Real-time mute toggle for sound cards from web UI
- Controller and metadata roles for player registration
- Hardware volume slider always visible on player cards
- Custom sink names for display
- Automatic reconnection for failed autostart players
- Onboarding wizard for first-time setup
- Custom sink creation and management
- Sound card profile configuration UI
- Test tone generation for audio verification

### Fixed
- Volume preserved across track changes (no more volume reset when new track starts)
- Startup volume synced to Music Assistant immediately on connection
- Hardware volume limits respected during initialization
- SendSpin protocol GoodbyeReason values now valid (fixes protocol compliance)
- Failed players removed before reconnection attempt
- Health endpoint corrected to `/api/health` (was `./health`)
- UI slider interaction and tooltip issues
- Sink descriptions with spaces and special characters now handled correctly
- Tooltip persistence issues by properly disposing old instances

### Changed
- Volume limit control moved from player level to card level
- Decoupled CI/CD workflow - Docker Hub login failures no longer block GHCR/HASSIO pushes
- Build version displayed on main page for easy version identification
- Migrated from PortAudio to direct PulseAudio API for improved stability
- Removed ALSA backend in favor of PulseAudio-only architecture

### Technical
- SendSpin.SDK upgraded from 3.x to 5.2.0
- Implemented dual-volume system with separate startup and runtime volume handling
- Volume grace period prevents sync battles during player startup
- New custom sinks service for dynamic audio routing
- Card profile service for persistent sound card configuration

---

## [2.0.15] - Sound Card Mute Control

### Added
- **Real-time mute control**: Mute/unmute sound cards instantly from the web UI
  - New mute toggle button on each sound card in Settings > Sound Card Setup
  - Changes take effect immediately without affecting boot preferences
  - API endpoint: `PUT /api/cards/{id}/mute`
- **Boot mute preference**: Configure cards to start muted or unmuted on boot
  - Set via dropdown in Sound Card Setup UI (Not set / Muted / Unmuted)
  - Persisted to `card-profiles.yaml` alongside profile selection
  - Applied after profiles are restored, affecting newly created sinks
  - API endpoint: `PUT /api/cards/{id}/boot-mute`
- **Mute state indicators**: UI shows current mute state with visual feedback
  - Icons indicate muted/unmuted status
  - Labels show "(boot)" or "(manual)" to distinguish preference vs manual change

### Technical
- Added `GetSinksMuteStates()` to `PulseAudioCardEnumerator` for batch mute queries
- Extended `PulseAudioCard` model with `IsMuted`, `BootMuted`, and `BootMuteMatchesCurrent`
- Refactored `GetSinksByCard()` parsing for cleaner block-based approach
- Boot mute preferences are applied via `ApplyBootMutePreferenceAsync()` after profile restoration

### CI/CD
- **Decoupled Docker workflow**: Separated build and push into independent jobs
  - Docker Hub login failures no longer block GHCR/HASSIO pushes
  - Enables fork contributions without Docker Hub credentials
  - Build cache is warmed once and reused across all registry pushes

---

## [2.0.14] - ALSA Latency Detection & Delay Offset

### Fixed
- **ALSA sync offset on USB/virtual devices**: Fixed constant sync error (~200ms) on devices where ALSA allocates larger buffers than requested
  - Now queries actual buffer size via `snd_pcm_get_params` instead of using hardcoded 50ms target
  - USB audio devices, dmix, and PulseAudio-bridged devices now report accurate latency
  - Eliminates runaway buffer growth caused by sync correction responding to phantom offset
- **Delay offset not applied**: Fixed player delay offset setting not being applied to the SDK
  - Now properly sets `ClockSync.StaticDelayMs` for immediate effect
  - Delay is applied at player creation and persisted across restarts
  - Allows fine-tuning synchronization between players (±5000ms range)

### Technical
- Added `AlsaNative.GetParams()` and `AlsaNative.GetDelay()` P/Invoke bindings
- Added `AlsaNative.CalculateLatencyMs()` helper for buffer-to-latency conversion
- Both initial connection and reconnection now query actual ALSA buffer parameters
- Added `PlayerManagerService.SetDelayOffset()` method for runtime delay adjustment

---

## [2.0.13] - Unified Polyphase Resampler & Stats for Nerds

### Fixed
- **Warbling artifacts with hi-res output**: Eliminated audio warbling during 96kHz/192kHz playback with sync correction active
- **TPDF dithering**: Fixed dithering to use proper triangular probability distribution instead of rectangular

### Changed
- **Unified polyphase resampler**: Replaced dual-resampler chain with single high-quality resampler
  - Combines static rate conversion AND dynamic sync adjustment in one pass
  - 64-phase polyphase filter bank with Kaiser window (β=6.0)
  - Fractional phase interpolation for seamless rate changes
  - No more aliasing from linear interpolation on upsampled signals
- **SendSpin.SDK 3.3.1**: Added OutputFormat properties for accurate format reporting

### Added
- **Stats for Nerds**: Real-time audio diagnostics panel accessible from each player card
  - Audio format info (input/output rates, channels, bit depth, bitrate)
  - Sync status with color-coded error display (green <5ms, yellow <20ms, red >20ms)
  - Buffer statistics (level, underruns, overruns)
  - Clock sync details (offset, drift rate, measurement count)
  - Resampler info (conversion ratio, quality preset, effective ratio)
  - Throughput counters (samples read/written, dropped/inserted)
  - Dark-themed modal with 500ms auto-refresh polling
- **Configurable quality presets**: Choose resampler quality based on CPU/quality tradeoff
  - `HighestQuality`: 128 phases, 48 taps (~48KB filter bank)
  - `MediumQuality`: 64 phases, 32 taps (~16KB filter bank) [DEFAULT]
  - `LowResource`: 32 phases, 24 taps (~6KB filter bank)
- Quality can be changed at runtime (filter bank rebuilds on next Read)

### Technical
- New `UnifiedPolyphaseResampler` replaces `SampleRateConverter` + `ResamplingAudioSampleSource`
- Thread-safe playback rate updates via atomic double (no locks)
- Same-rate passthrough optimization when inputRate == outputRate and rate == 1.0
- New `/api/players/{name}/stats` endpoint for real-time diagnostics

---

## [2.0.12] - Audio Quality & PulseAudio Fixes

### Fixed
- **Audio artifacts from sync correction**: Eliminated clicks/pops caused by frame drop/insert by configuring SDK to use only smooth rate adjustment
- **Resampler transition pops**: Fixed audible pops when rate changes by never bypassing resampler (maintains continuous interpolation state)
- **PulseAudio timing jitter**: Wider deadband (5ms entry / 2ms exit) tolerates PulseAudio's ~15ms timing variability

### Changed
- **Sendspin.SDK 3.3.0**: Added `SyncCorrectionOptions` API for platform-specific tuning
- **Timer-based PulseAudio scheduling**: Switched to `tsched=1` for more accurate timing
- **Dynamic ALSA enumeration**: Uses `/proc/asound/cards` instead of udev for better Docker compatibility
- **Resampling threshold**: Increased to 200ms to disable Tier 3 frame drop/insert entirely
- **Max speed correction**: Increased to 4% (from 2%) for more responsive sync adjustment

---

## [2.0.11] - Volume Stability & SDK 3.0.1

### Fixed
- **Volume change crash**: Fixed critical issue where adjusting volume from Music Assistant would crash the player
- **Volume reset on playback**: Fixed volume being reset to 100% when playback starts - player now pushes configured volume to server after connecting

### Changed
- **Sendspin.SDK 3.0.1**: Includes hysteresis fix for sync correction (entry: 2ms, exit: 0.5ms) preventing resampler oscillation

---

## [2.0.10] - Connection & Lifecycle Fixes

### Fixed
- **Connection cancelled on second player**: Fixed bug where creating a second player would cancel the first player's connection (was using HTTP request token instead of player's own token)
- **Volume control when disconnected**: Setting volume on a stopped player no longer throws 500 error
- **No way to start stopped player**: Added `/api/players/{name}/start` endpoint to restart stopped players

### Changed
- Improved error handling throughout player lifecycle
- Better state management for player start/stop operations

---

## [2.0.9] - SDK 3.0.0 & Faster Startup

### Changed
- **Sendspin.SDK 3.0.0**: Uses `HasMinimalSync` (2 measurements) instead of full convergence for much faster playback start
- Reduced convergence timeout from 5000ms to 1000ms
- Typical startup time now 300-500ms instead of several seconds

---

## [2.0.8] - Resampler Transition Fix

### Fixed
- **Audio glitch on sync correction start**: Fixed discontinuity when transitioning from bypass to resampling mode by resetting fractional position

---

## [2.0.7] - Tiered Sync Correction

### Added
- **Resampling-based sync correction**: Smooth playback rate adjustment (±4%) using linear interpolation
- **ResamplingAudioSampleSource**: New audio source wrapper that subscribes to SDK's `TargetPlaybackRateChanged` event
- **Diagnostic logging**: Resampler mode changes (BYPASS/SPEEDUP/SLOWDOWN) logged for debugging

### Changed
- **Sendspin.SDK 2.2.1**: Tiered sync correction with deadband → resampling → frame drop/insert
- Sync correction now uses gradual rate changes before resorting to sample dropping/insertion

---

## [2.0.0] - Complete C# Rewrite

### Breaking Changes

- **Complete rewrite from Python to C# ASP.NET Core 8.0** - The entire application has been rebuilt from scratch
- **Sendspin-only support** - Squeezelite and Snapcast player types have been removed
- **Single unified Docker image** - No more slim variants; one image for all deployments
- **New API structure** - Endpoints follow ASP.NET Core patterns (similar routes, updated responses)

### Added

- **SendSpin.SDK 2.0.0** - Native C# SDK for Music Assistant Sendspin protocol
- **PortAudioSharp2** - Cross-platform audio output via PortAudio
- **SignalR** - Real-time player status updates over WebSocket
- **Swagger/OpenAPI** - Interactive API documentation at `/docs`
- **Health checks** - ASP.NET Core health check endpoint at `/api/health`
- **Self-contained deployment** - Single executable with all .NET dependencies bundled
- **Delay offset control** - Per-player audio delay compensation for multi-room sync
- **Unified configuration** - YAML-based player configuration with hot-reload support

### Removed

- **Squeezelite provider** - SlimProto/LMS support removed (use Music Assistant instead)
- **Snapcast provider** - Snapcast client support removed
- **Python runtime** - Flask, Pydantic, PyYAML no longer needed
- **Multiple base images** - No more Debian vs Alpine variants
- **Slim image variant** - Single unified image replaces all variants
- **Process manager complexity** - SDK handles player lifecycle internally
- **gunicorn** - ASP.NET Core Kestrel server handles all requests

### Changed

- **Port remains 8096** - Web interface accessible at same port
- **Config file format** - YAML structure slightly updated for C# serialization
- **Audio device detection** - Now uses PortAudio exclusively (no ALSA/PulseAudio split)
- **Volume control** - Uses ALSA amixer commands on Linux (same as before)
- **Ingress support** - Full Home Assistant ingress compatibility maintained

### Migration Guide

If upgrading from v1.x:

1. **Backup your configuration** - Player configs may need manual recreation
2. **Remove Squeezelite/Snapcast players** - These are no longer supported
3. **Recreate Sendspin players** - Same device/name, but configuration format changed
4. **Update docker-compose.yml** - New image tag, simpler configuration

For LMS users: Consider running Music Assistant alongside LMS, or use a standalone Squeezelite container.

---

## [1.2.13] - Fix Crash Logging

### Fixed
- **Faulthandler now actually writes to file**: Fixed bug where second `faulthandler.enable()` call was overriding the first, causing crash traces to go to stderr (not captured) instead of the file

### Notes
- Crash traces are written to `/data/logs/crash.log`
- On restart after a crash, the contents are printed to supervisor logs with "PREVIOUS CRASH DETECTED" banner
- The crash.log is cleared after being displayed

---

## [1.2.12] - Persistent Crash Logging

### Changed
- **Crash traces now written to file**: Faulthandler output is saved to `/data/logs/crash.log` (in addition to stderr)
- **Previous crash detection**: On startup, if a crash.log exists from a previous run, its contents are printed to the supervisor log
- This ensures crash diagnostics are captured even if stderr buffer doesn't flush before the segfault

### Notes
- After a crash, restart the add-on and check the supervisor logs for "PREVIOUS CRASH DETECTED" message
- The crash.log is cleared after being displayed to avoid repeated warnings

---

## [1.2.11] - Crash Diagnostics

### Added
- **Faulthandler enabled**: Python stack traces will now be printed on segfaults to help diagnose crashes
- This will show exactly which Python code was running when a native library (PortAudio, etc.) crashes

---

## [1.2.10] - Stability Improvements

### Added
- Signal handlers (SIGTERM, SIGINT) for graceful shutdown on HAOS
- Enhanced startup logging with environment details (log path, config path)

### Changed
- Process manager now uses safer subprocess handling that works across all container environments
- Improved error handling around process group creation (os.setsid)

---

## [1.2.9] - Fix Ingress & Sendspin Device Detection

### Fixed
- **404 on /api/providers through Ingress**: Moved Swagger UI from `/api/docs` to `/docs` to avoid route conflicts with HA Ingress proxy
- **Empty Sendspin device list on HAOS**: Added PulseAudio sink fallback when PortAudio doesn't detect any devices
- **Test tone fails on PulseAudio sinks**: Added `paplay` support for testing Bluetooth and PulseAudio devices (e.g., `bluez_sink.XXX.a2dp_sink`)
- The player type dropdown was empty when accessed through HA sidebar (now fixed)

---

## [1.2.8] - Fix Provider Detection & API Error Handling

### Fixed
- **Empty player type dropdown**: Providers now fall back to showing all registered providers (with availability status) when no binaries are found in PATH
- **JSON parsing errors on device test**: Added global error handlers to return JSON instead of HTML for all 500 errors
- **Binary detection on HAOS**: Moved squeezelite to `/usr/bin/` and added explicit PATH configuration in startup script
- **Cross-origin access issues**: Added CORS headers to support both Ingress and direct access

### Added
- Detailed logging for provider availability checks (shows PATH when binary not found)
- Console logging in JavaScript for API debugging
- Binary verification step during Docker build
- Fallback PATH discovery for binaries in non-standard locations

### Changed
- Startup script now logs full PATH and binary locations for easier debugging
- Provider dropdown shows "(not installed)" for unavailable providers

---

## [1.2.7] - Fix Audio Device Detection on HAOS

### Fixed
- **No audio devices on HAOS**: Now uses PulseAudio (`pactl list sinks`) for device detection on HAOS instead of ALSA (`aplay -l`)
- **Sendspin shows no devices**: Added stderr capture and logging for `sendspin --list-audio-devices` to diagnose PortAudio issues
- **Devices missing after reboot**: PulseAudio detection is more reliable than ALSA on HAOS

### Changed
- AudioManager now auto-detects environment and uses appropriate backend (PulseAudio on HAOS, ALSA on standalone Docker)

---

## [1.2.6] - Fix PortAudio Segfault on HAOS

### Fixed
- **Segmentation fault on HAOS startup**: Made `sounddevice`/`numpy` imports lazy to avoid PortAudio C extension crash during module load
- PortAudio initialization on Alpine Linux (HAOS) can segfault before Python exception handling catches it
- Libraries are now only imported when `play_test_tone()` is actually called, not at app startup

---

## [1.2.5] - Fix HAOS Startup Crash

### Fixed
- **FileNotFoundError on HAOS startup**: App now correctly uses `LOG_PATH` and `CONFIG_PATH` environment variables instead of hardcoded `/app/logs` and `/app/config` paths
- Creates log directory before initializing file logging handler
- HAOS add-on sets these paths to `/data/logs` and `/data` which weren't being respected

---

## [1.2.4] - Simplify Add-on Config

### Changed
- Removed direct port exposure; now uses ingress only (sidebar access)
- Removed `default_server_ip` option; set server IP per-player in web UI instead
- Add-on configuration now only has `log_level` setting

---

## [1.2.2] - Startup Fix

### Fixed
- **Segmentation fault on startup**: Replaced gunicorn with Flask's built-in server to avoid fork-related crashes with SocketIO and audio libraries (sounddevice/PortAudio)
- The gunicorn pre-fork model caused segfaults when native audio libraries were initialized before the fork

### Technical Details
- Flask's development server is sufficient for home automation with limited concurrent users
- Eliminates race conditions between gunicorn worker forks and SocketIO/audio initialization

---

## [1.1.0] - Snapcast & HAOS Support

### Added
- Snapcast player provider for synchronized multiroom audio
- Home Assistant OS add-on support with PulseAudio integration
- Environment detection module for automatic Docker/HAOS adaptation
- Host ID auto-generation for Snapcast players
- Latency compensation configuration for Snapcast

### Changed
- Audio backend automatically switches between ALSA (Docker) and PulseAudio (HAOS)
- Updated documentation for all three player backends
- Improved provider architecture with consistent interfaces

### Notes
- Squeezelite and Snapcast use ALSA devices (`hw:X,Y`) in standalone Docker
- All providers use PulseAudio when running as HAOS add-on
- Sendspin continues to use PortAudio device indices

---

## [1.0.0] - Initial Release

### Added
- Multi-room audio player management via web interface
- Squeezelite player support (LMS/SlimProto protocol)
- Sendspin player support (Music Assistant native)
- Snapcast player support (synchronized multiroom)
- PulseAudio integration for HAOS audio system
- Ingress support for seamless HA sidebar integration
- Real-time player status via WebSocket
- Individual volume control per player
- Audio device auto-detection
- Persistent configuration across restarts

### Notes
- This is an experimental add-on
- Requires `full_access` permission for audio device access
- Uses Home Assistant's PulseAudio system (hassio_audio)
