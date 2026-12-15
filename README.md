# ConfAudioHub

**Open-source Windows Software Dugan Automixer & Multi-Mic Virtual Audio Hub for Hybrid Conference Rooms**

<p align="center">
  <strong>English</strong> | <a href="README_CN.md">简体中文</a>
</p>

<p align="center">
  <a href="https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest"><img src="https://img.shields.io/github/v/release/FJLYLeoQiu/ConfAudioHub?color=22c55e&label=Download" alt="Latest Release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/FJLYLeoQiu/ConfAudioHub?color=blue" alt="MIT License"></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0ea5e9" alt="Platform Windows 10/11 x64">
  <img src="https://img.shields.io/badge/.NET%208-WPF%20%2B%20NAudio%20WASAPI-6366f1" alt=".NET 8 WPF + NAudio WASAPI">
  <a href="COMPATIBILITY.md"><img src="https://img.shields.io/badge/Hardware-Compatibility%20Matrix-f59e0b" alt="Hardware Compatibility"></a>
</p>

![ConfAudioHub Architecture Overview](docs/images/architecture.svg)

![ConfAudioHub Desktop UI](docs/images/微信图片_2026-12-11_113452_980.png)

---

## Why ConfAudioHub?

Setting up a medium-to-large hybrid conference room usually forces an awkward choice: either rely on a single USB speakerphone that fails to pick up voices across the table, or spend **\$3,000–\$10,000+** on commercial hardware DSPs (Biamp, Q-SYS, Shure IntelliMix) and ceiling arrays.

**ConfAudioHub** bridges that gap in pure software on Windows 10/11. It aggregates **multiple USB speakerphones (e.g., 2–4× Jabra Speak 750 / Poly / Anker / Yealink), in-ear Bluetooth headsets, and a 3.5mm room PA system** into a single clean virtual microphone for **Zoom, Microsoft Teams, Google Meet, Tencent Meeting, or OBS**—with real-time Dugan automixing, smart mic handover, SIMD echo cancellation, and clock-drift compensation.

> **Zero-Install Download**: Grab `ConfAudioHub-win-x64.zip` from [**GitHub Releases**](https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest), unzip, and double-click `ConfAudioHub.exe`. No .NET SDK or Visual Studio required.

---

## Key Capabilities (`v0.7.0-stage3`)

- **Real-Time Multi-Device WASAPI Mixing (48 kHz / 10 ms)**: PI-controlled drift-compensating ring buffers align independent USB and Bluetooth hardware clocks across multi-hour meetings, running on a **zero-GC hot path** with hot config reload, fail-safe Room PA hot-swap, and 1.5s automatic endpoint reconnection.
- **V0.7 Smart Mic Selection & Host Dynamic Tracking (Stage 2 + Stage 3)**:
  - **Dual-Track Lock-Free Quality Telemetry**: Separately tracks pre-AEC/pre-AGC physical pickup quality (`RawMicQuality`) and post-DSP output quality (`ProcessedAudioQuality`) via lock-free SeqLock snapshots, alongside per-device buffer stability and clock-drift health.
  - **Anti-Ping-Pong Smart Pickup (`SmartPickupCoordinator`)**: Selects the best physical mic from raw SNR, tracks a walking host across mics with smooth asymmetric crossfade handover (hysteresis, confirmation window, minimum hold time, and 0 ms instant fault failover), and activates unity-normalized `CoSpeaker` gain sharing during simultaneous double-talk. *(Defaults to `EnableSmartPickup = false` for 100% classic Dugan fallback.)*
- **4 One-Click Room Presets**:
  - `Jabra Default` — Multi-speakerphone anti-howling mode (local N-1 intercom & 3.5mm PA off by default).
  - `Mics + Room PA` — Speakerphones capture audio only (internal speakers muted); remote audio routes cleanly to the 3.5mm room PA.
  - `In-Ear Headsets` — Full-duplex remote audio + local N-1 room intercom (excludes self to prevent echo).
  - `Hybrid Hall` — Per-channel role routing (`Speakerphone` vs. `In-Ear Headset`) that suppresses speakerphone bleed into headsets.
- **3-Second Auto Acoustic Calibration + SIMD 40 ms NLMS AEC**: Measures ambient noise floor, estimates round-trip acoustic delay via chirp cross-correlation, aligns the SIMD-vectorized NLMS echo canceller with per-channel reference gain, and applies remote-PA ducking without clipping double-talk.
- **Engine-Level Privacy Mute & Zero-Residue Buffers**: Global private-discussion mode (`Ctrl+Alt+P`) blocks outbound audio at the mixer engine level and mutes multitrack recording; muted channels continuously drain ring buffers so unmuting never bursts stale audio.
- **USB Physical Port & `ContainerId` Dongle Pairing**: Distinguishes identical USB receivers (e.g., 4× Jabra Link 370) via `DEVPKEY_Device_LocationInfo` and `ContainerId`, pairs mic + earpiece automatically, and preserves offline channel slots across replugs.
- **Zero-Blocking Async Multitrack WAV Recording + VAD Timeline**: Dedicated background I/O thread records isolated per-speaker WAV tracks + full conference mix (`98_完整会议混音.wav`) + `speech_segments.json` timestamps, with automatic WAV header recovery after unexpected shutdowns.
- **LAN Mobile Remote Console & Global Hotkeys**: Token-authenticated (`128-bit`, URL fragment + `X-Auth-Token`, per-IP rate limiting) local web remote on port `5188` for trusted LANs, plus `Ctrl+Alt+M` (mute all) and `Ctrl+Alt+P` (private room discussion).

---

## Quick Start (Windows 10 / 11)

### Option 1: Prebuilt Portable Executable (Recommended)
1. Install [VB-Cable](https://vb-audio.com/Cable/) *(the free single cable is enough for multi-mic aggregation; add `VB-Cable A/B` if you also want bidirectional routing to headsets and Room PA)*.
2. Download `ConfAudioHub-win-x64.zip` from [**Latest Release**](https://github.com/FJLYLeoQiu/ConfAudioHub/releases/latest), extract, and run `ConfAudioHub.exe`.
3. Click **Virtual Cable** in the top bar and select `CABLE Input`, add your microphones, and click **Start Mixing**.
4. In **Zoom / Microsoft Teams / Google Meet / Tencent Meeting**, select `CABLE Output` as your microphone.

### Option 2: Build from Source
Requires [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows x64:

```powershell
# Run the desktop app
dotnet run --project src/ConfAudioHub/ConfAudioHub.csproj

# Run all unit tests (32 tests)
dotnet test tests/ConfAudioHub.UnitTests/ConfAudioHub.UnitTests.csproj

# Publish self-contained single-file executable
dotnet publish src/ConfAudioHub/ConfAudioHub.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

---

## Roadmap & How to Help

ConfAudioHub is actively evolving toward a global, hardware-agnostic conference room audio hub:

- [x] **v0.6.x**: Multi-device WASAPI mixer, Dugan automixer, SIMD 40 ms NLMS AEC, 3s acoustic calibration, async multitrack WAV, LAN remote.
- [x] **v0.7.0-stage2 / stage3**: Dual-track lock-free quality telemetry + `SmartPickupCoordinator` (raw-SNR mic selection, host tracking, double-talk `CoSpeaker` sharing).
- [ ] **v0.7.0-stage4**: UI toggle & live telemetry dashboard for Smart Pickup + full multi-device real-room verification.
- [ ] **Global Usability**: English/Chinese UI localization (`i18n`), Winget / Scoop packaging, open-source code signing, and crowdsourced hardware compatibility matrix.

Want to get involved? Check out:
- [**CONTRIBUTING.md**](CONTRIBUTING.md) — Architecture guide, real-time audio coding rules, and `good first issue` ideas.
- [**COMPATIBILITY.md**](COMPATIBILITY.md) — Tested microphones, USB dongles, and meeting apps (help us expand it with your hardware!).
- [**GitHub Issues**](https://github.com/FJLYLeoQiu/ConfAudioHub/issues) — Report bugs, request features, or submit a Hardware Compatibility Report.

---

## Documentation

- [README_CN.md](README_CN.md) — 简体中文完整说明
- [CONTRIBUTING.md](CONTRIBUTING.md) — Contributor & Architecture Guide
- [COMPATIBILITY.md](COMPATIBILITY.md) — Hardware & Meeting App Compatibility Matrix
- [CHANGELOG.md](CHANGELOG.md) — Full Version History (`v0.1.0` – `v0.7.0-stage3`)
- [docs/FIELD_TEST_MANUAL.md](docs/FIELD_TEST_MANUAL.md) — Field Testing & Acoustic Troubleshooting Manual (Chinese)
- [docs/V0.7_ITERATION_LOG.md](docs/V0.7_ITERATION_LOG.md) — V0.7.x Engineering & Review Log (Chinese)
- [docs/SYSVAD_MIGRATION.md](docs/SYSVAD_MIGRATION.md) — Future Custom SysVAD Virtual Audio Driver Notes (Chinese)

## License

Released under the [MIT License](LICENSE).
