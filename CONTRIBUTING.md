# Contributing to ConfAudioHub

Thank you for your interest in contributing to **ConfAudioHub**! Whether you are an audio/DSP engineer, a .NET/WPF developer, a translator, or an AV/IT admin testing conference room hardware, your help is welcome.

---

## Ways to Contribute

You don't need to write DSP code to make a meaningful impact:

1. **Hardware Compatibility Reports**: Test ConfAudioHub with your USB speakerphones, Bluetooth headsets, or audio interfaces and open a *Hardware Compatibility Report* issue so we can grow [COMPATIBILITY.md](COMPATIBILITY.md).
2. **Localization & Docs**: Help translate the WPF UI (`MainWindow.xaml`, `TutorialWindow.xaml`) and guides into English, Japanese, German, Spanish, French, etc.
3. **UI/UX & Desktop Polish**: System tray behavior, custom hotkey settings, live Smart Pickup telemetry widgets, dark/light theme refinements.
4. **DSP & Real-Time Audio Engineering**: Unit tests for edge cases, echo cancellation tuning, WASAPI device hotplug resilience, or future virtual audio driver integration.

---

## Project Structure

```text
ConfAudioHub/
├── src/ConfAudioHub/
│   ├── Dsp/          # NLMS AEC, Dugan automixer, SmartPickupCoordinator, acoustic calibrator, quality monitors
│   ├── Engine/       # AudioRoutingEngine (10ms real-time MixLoop, WASAPI capture/render, ring buffers)
│   ├── Models/       # Config, telemetry snapshots, smart pickup models
│   ├── Services/     # USB/ContainerId device discovery, async WAV recorder, LAN remote server, hotkeys
│   ├── ViewModels/   # MVVM bindings for WPF UI
│   └── *.xaml(.cs)   # MainWindow, TutorialWindow, App entry
├── tests/ConfAudioHub.UnitTests/   # xUnit tests covering DSP, drift buffers, SeqLock, SmartPickup
├── docs/                           # Field test manual, V0.7 iteration log, SysVAD notes
└── scripts/                        # Helper build/run scripts
```

---

## Local Development Setup

### Prerequisites
- Windows 10 / 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Optional for live routing tests: [VB-Cable](https://vb-audio.com/Cable/)

### Build & Test

```powershell
# Restore & build
dotnet build ConfAudioHub.sln -c Debug

# Run unit tests (must pass before opening a PR)
dotnet test tests/ConfAudioHub.UnitTests/ConfAudioHub.UnitTests.csproj

# Run the desktop application
dotnet run --project src/ConfAudioHub/ConfAudioHub.csproj
```

---

## Real-Time Audio Engineering Rules (Important)

ConfAudioHub processes multi-channel 48 kHz audio in a **10 ms real-time loop** (`AudioRoutingEngine.MixLoop`). Pull requests touching `Engine/` or `Dsp/` must follow these invariants:

1. **Zero-GC Hot Path**: Never allocate objects, LINQ enumerables, closures, `List<T>` growth, or string formatting inside the 10 ms `MixLoop` or per-frame DSP callbacks. Pre-allocate buffers and use `readonly struct` / `Span<T>`.
2. **Lock-Free Telemetry (SeqLock)**: Never take heavy locks between the audio thread and UI/telemetry readers. Use atomic SeqLock snapshots and never expose torn/unvalidated structs on spin exhaustion.
3. **Monotonic Timing**: Use `MonotonicClock` (never `DateTime.UtcNow`) for all real-time intervals, hold timers, and drift tracking.
4. **Raw vs. Processed Separation**: Smart mic selection (`SmartPickupCoordinator`) must evaluate pre-AEC/pre-AGC physical pickup quality (`RawMicQuality`) only when `RawHasValidSpeech == true`, never post-AGC output levels.
5. **Safe Defaults & Fallback**: Experimental or intelligent routing features must remain opt-in or cleanly fall back to the classic Dugan automixer without breaking existing room presets.
6. **Honest Verification**: Clearly state in your PR what was verified via unit tests vs. real hardware/acoustic room testing. Never claim unverified hardware behavior.

---

## Pull Request Workflow

1. Fork the repository and create a feature branch from `main` (e.g., `feat/i18n-en`, `fix/wasapi-hotplug`).
2. Keep PRs focused on a single feature, fix, or documentation improvement.
3. Add or update unit tests in `tests/ConfAudioHub.UnitTests/` for any logic changes.
4. For substantive feature/fix PRs, also update `CHANGELOG.md` (and `README.md` / `README_CN.md` if user-facing behavior changed).
5. Ensure `dotnet test` passes cleanly and open a PR using the repository PR template.
