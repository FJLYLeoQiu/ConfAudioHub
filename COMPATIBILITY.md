# Hardware & Meeting App Compatibility Matrix

ConfAudioHub works with standard Windows WASAPI audio endpoints, so most USB speakerphones, USB microphones, Bluetooth headsets, and analog audio interfaces should work out of the box.

This matrix tracks **real-world community verification**. Have you tested ConfAudioHub with a device not listed here? [**Submit a Hardware Compatibility Report**](https://github.com/FJLYLeoQiu/ConfAudioHub/issues/new?template=hardware_compatibility.yml) to help expand this list!

---

## Status Legend

- **Target / Primary Design**: Primary hardware profile used during architecture design.
- **Community Testing Needed**: Expected to work via standard WASAPI; real-room community test reports welcome.
- **Verified**: Confirmed working in real multi-device meeting room tests by maintainers or contributors.
- **Known Limitations**: Works with caveats noted in the remarks column.

---

## USB Speakerphones & Conference Mics

| Device | Connection / Dongle | Multi-Unit Pairing | Status | Notes |
| :--- | :--- | :--- | :--- | :--- |
| **Jabra Speak 750** | Jabra Link 370 / USB | USB Port + `ContainerId` | Target / Primary Design | Designed for 1–4× simultaneous units; multi-unit acoustic room verification ongoing for V0.7 Stage 3. |
| **Jabra Speak 510 / Speak2 75** | USB / Link 380 | Standard WASAPI | Community Testing Needed | Reports welcome on multi-unit dongle pairing. |
| **Poly Sync 20 / 40 / 60** | USB / BT600 | Standard WASAPI | Community Testing Needed | Looking for real-room AEC & Dugan feedback. |
| **Anker PowerConf S3 / S500** | USB / Dongle | Standard WASAPI | Community Testing Needed | Looking for multi-unit clock drift reports. |
| **Yealink CP700 / CP900** | USB / BT50 | Standard WASAPI | Community Testing Needed | Reports welcome. |
| **USB Condenser / Wireless Lav Mics** (Rode, Shure, DJI Mic, etc.) | USB-C / UAC | Standard WASAPI | Community Testing Needed | Great candidates for `MicRole.Host` tracking. |

---

## Headsets & Room PA Output

| Device Type | Connection | Status | Notes |
| :--- | :--- | :--- | :--- |
| **In-Ear Bluetooth Headsets (UAC Dongle)** | USB Audio Dongle | Target / Primary Design | Supports N-1 local room intercom + remote audio. |
| **3.5mm Analog Room PA / Mixer** | Motherboard / USB DAC Line-Out | Target / Primary Design | Supports fail-safe hot-swap & 3s acoustic loop calibration. |

---

## Virtual Audio Cables & Meeting Apps

| Software | Role | Status | Notes |
| :--- | :--- | :--- | :--- |
| **VB-Cable (Free)** | Virtual Mic (`CABLE Input` → `CABLE Output`) | Target / Primary Design | Required for 1-way multi-mic aggregation into meeting apps. |
| **VB-Cable A + B** | Bidirectional Routing | Target / Primary Design | Needed when forwarding remote meeting audio to headsets + Room PA. |
| **Zoom** | Meeting App | Community Testing Needed | Select `CABLE Output` as Microphone; disable Zoom aggressive AGC/noise suppression if using ConfAudioHub DSP. |
| **Microsoft Teams** | Meeting App | Community Testing Needed | Select `CABLE Output` as Microphone. |
| **Google Meet** | Meeting App | Community Testing Needed | Select `CABLE Output` as Microphone in browser audio settings. |
| **Tencent Meeting (腾讯会议)** | Meeting App | Target / Primary Design | Select `CABLE Output` as Microphone. |
| **OBS Studio** | Streaming / Recording | Community Testing Needed | Add `CABLE Output` as Audio Input Capture. |
