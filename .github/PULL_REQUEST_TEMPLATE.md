## Summary
<!-- Briefly describe what this PR changes and why. -->

## Type of Change
- [ ] Bug fix
- [ ] New feature / enhancement
- [ ] Localization / documentation
- [ ] Unit tests / refactoring

## Verification
- [ ] `dotnet test tests/ConfAudioHub.UnitTests/ConfAudioHub.UnitTests.csproj` passes locally
- [ ] Real-time audio hot-path rules checked (zero-GC in `MixLoop`, lock-free SeqLock, `MonotonicClock`) — *if touching `Engine/` or `Dsp/`*
- [ ] Real hardware / acoustic room tested *(if not tested on physical hardware, state `Pending real-hardware verification`)*
- [ ] Updated `CHANGELOG.md` / `README.md` / `README_CN.md` if user-facing

## Additional Notes
<!-- Screenshots, test output, or hardware setup details if applicable. -->
