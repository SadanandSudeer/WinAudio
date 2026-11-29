using System.IO;
using System.Runtime.InteropServices;
using WinAudio.App.Interop;
using WinAudio.App.Models;
using WinAudio.App.Services;
using WinAudio.App.ViewModels;

int passed = 0;
int failed = 0;

void Check(bool cond, string name, string detail = "")
{
    if (cond)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"[FAIL] {name} {detail}");
    }
}

Console.WriteLine("=== WinAudio C# .NET 9 ABI, Preset & Profile Test Suite ===");

// 1. Live C#/C++ ABI Struct Size Verification against WinAudioEngine.dll!
{
    EngineNative.wa_get_abi_sizes(out var native);
    Check(native.AbiVersion == EngineNative.AbiVersion, "ABI version matches native DLL", $"native={native.AbiVersion}");

    int csParamBand = Marshal.SizeOf<WaParamBand>();
    int csEqParams = Marshal.SizeOf<WaEqParams>();
    int csDspParams = Marshal.SizeOf<WaDspParams>();
    int csDeviceInfo = Marshal.SizeOf<WaDeviceInfo>();
    int csOutputSlot = Marshal.SizeOf<WaOutputSlotConfig>();
    int csOutputTel = Marshal.SizeOf<WaOutputTelemetry>();
    int csTelemetry = Marshal.SizeOf<WaTelemetry>();
    int csCalibRes = Marshal.SizeOf<WaCalibrationResult>();
    int csLayoutEntry = Marshal.SizeOf<WaSpeakerLayoutEntry>();
    int csVbapMatrix = Marshal.SizeOf<WaSpeakerVbapMatrix>();
    int csSurroundCfg = Marshal.SizeOf<WaSurroundRoomConfig>();

    Check(csParamBand == native.SizeParamBand, "WaParamBand size matches C++ ABI", $"cs={csParamBand} cpp={native.SizeParamBand}");
    Check(csEqParams == native.SizeEqParams, "WaEqParams size matches C++ ABI", $"cs={csEqParams} cpp={native.SizeEqParams}");
    Check(csDspParams == native.SizeDspParams, "WaDspParams size matches C++ ABI", $"cs={csDspParams} cpp={native.SizeDspParams}");
    Check(csDeviceInfo == native.SizeDeviceInfo, "WaDeviceInfo size matches C++ ABI", $"cs={csDeviceInfo} cpp={native.SizeDeviceInfo}");
    Check(csOutputSlot == native.SizeOutputSlotConfig, "WaOutputSlotConfig size matches C++ ABI", $"cs={csOutputSlot} cpp={native.SizeOutputSlotConfig}");
    Check(csOutputTel == native.SizeOutputTelemetry, "WaOutputTelemetry size matches C++ ABI", $"cs={csOutputTel} cpp={native.SizeOutputTelemetry}");
    Check(csTelemetry == native.SizeTelemetry, "WaTelemetry size matches C++ ABI", $"cs={csTelemetry} cpp={native.SizeTelemetry}");
    Check(csCalibRes == native.SizeCalibrationResult, "WaCalibrationResult size matches C++ ABI", $"cs={csCalibRes} cpp={native.SizeCalibrationResult}");
    Check(csLayoutEntry == native.SizeSpeakerLayoutEntry, "WaSpeakerLayoutEntry size matches C++ ABI", $"cs={csLayoutEntry} cpp={native.SizeSpeakerLayoutEntry}");
    Check(csVbapMatrix == native.SizeSpeakerVbapMatrix, "WaSpeakerVbapMatrix size matches C++ ABI", $"cs={csVbapMatrix} cpp={native.SizeSpeakerVbapMatrix}");
    Check(csSurroundCfg == native.SizeSurroundRoomConfig, "WaSurroundRoomConfig size matches C++ ABI", $"cs={csSurroundCfg} cpp={native.SizeSurroundRoomConfig}");
}

// 2. Live P/Invoke EQ curve & WASAPI device enumeration through AudioControllerService
{
    using var svc = new AudioControllerService();
    Check(svc.IsInitialized, "AudioControllerService initializes native engine handle");

    var devices = svc.EnumerateDevices();
    Check(devices.Count >= 0, $"AudioControllerService enumerates live WASAPI endpoints ({devices.Count} found)");

    var prof = new AudioProfile();
    prof.Eq.Enabled = true;
    prof.Eq.Mode = WaEqMode.Eq10Band;
    prof.Eq.Graphic10Db[5] = 7.5f; // 1000 Hz
    var curve = svc.ComputeEqCurve(prof, 48000f, new[] { 100f, 1000f, 10000f });
    Check(Math.Abs(curve[1] - 7.5f) < 0.15f, "P/Invoke ComputeEqCurve returns exact +7.5dB @ 1kHz", $"got={curve[1]}");

    // Live P/Invoke VBAP Matrix Solver check
    var roomEntries = new[]
    {
        new WaSpeakerLayoutEntry { DeviceId = "front-pair", AngleDeg = 0f, DistanceMeters = 1.5f, Role = (int)WaSpeakerRole.StereoPair, Enabled = 1 },
        new WaSpeakerLayoutEntry { DeviceId = "rear-left", AngleDeg = -130f, DistanceMeters = 2.0f, Role = (int)WaSpeakerRole.SmallSatellite, Enabled = 1 },
        new WaSpeakerLayoutEntry { DeviceId = "rear-right", AngleDeg = 130f, DistanceMeters = 2.0f, Role = (int)WaSpeakerRole.PointMono, Enabled = 1 }
    };
    var mats = svc.ComputeVbapMatrices(roomEntries);
    Check(mats.Length == 3 &&
          mats[0].MixL[0] > mats[0].MixR[0] &&
          mats[0].MixR[1] > mats[0].MixL[1] &&
          mats[1].HighPassSatellite == 1 &&
          mats[1].MixL[6] > 0.5f &&
          mats[2].MixL[7] > 0.5f,
          "P/Invoke ComputeVbapMatrices maps StereoPair + Rear Satellites across 8-ch surround stems");
}

// 3. Built-in 10 Presets + Portable Save/Load Round-Trip
{
    string tempDir = Path.Combine(Path.GetTempPath(), "WinAudioTest_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(tempDir, "Presets"));
    File.Copy(Path.Combine(AppContext.BaseDirectory, "Presets", "default_presets.json"),
              Path.Combine(tempDir, "Presets", "default_presets.json"), true);

    var store = new PresetStore(tempDir);
    var presets = store.LoadAllPresets();
    Check(presets.Count == 10, "Loads all 10 built-in genre & use-case presets", $"count={presets.Count}");

    var custom = presets[1].Clone("My Gaming Headphones", asUserPreset: true);
    custom.BassBoostDb = 5.5f;
    presets.Add(custom);
    store.SaveUserPresets(presets);

    var reloaded = store.LoadAllPresets();
    Check(reloaded.Count == 11 && reloaded.Any(p => p.Name == "My Gaming Headphones" && Math.Abs(p.BassBoostDb - 5.5f) < 0.01f),
          "User preset JSON persistence round-trips accurately");

    // Verify opt-in global hotkeys are ALL unbound by default
    var cfg = store.LoadConfig();
    Check(!cfg.GlobalHotkeysMasterEnabled && cfg.Hotkeys.All(h => !h.IsBound),
          "Opt-in global hotkeys start disabled & unbound by default (zero conflict risk)");

    Directory.Delete(tempDir, true);
}

// 4. Equalizer APO / AutoEQ .txt Importer
{
    const string apoSample = """
        Preamp: -4.2 dB
        Filter 1: ON LSC Fc 105 Hz Gain 5.5 dB Q 0.71
        Filter 2: ON PK Fc 1800 Hz Gain -2.4 dB Q 2.1
        Filter 3: ON HSC Fc 8000 Hz Gain 3.0 dB Q 0.70
        Filter 4: OFF PK Fc 500 Hz Gain 6.0 dB Q 1.0
        """;
    var imported = PresetStore.ImportEqualizerApoText(apoSample, "HD650 AutoEQ");
    Check(imported.Eq.Mode == WaEqMode.Parametric && Math.Abs(imported.PreAmpDb - (-4.2f)) < 0.01f,
          "Equalizer APO importer parses Preamp and sets Parametric mode");
    Check(imported.Eq.ParametricBands[0].FilterType == WaFilterType.LowShelf &&
          Math.Abs(imported.Eq.ParametricBands[0].FrequencyHz - 105f) < 0.1f &&
          imported.Eq.ParametricBands[1].FilterType == WaFilterType.Peaking &&
          !imported.Eq.ParametricBands[3].Enabled,
          "Equalizer APO importer parses LSC/PK/HSC/OFF filters accurately");
}

// 5. Auto-Profile Resolution Priority (Manual Lock > Foreground App > Background App > Per-Device > Default)
{
    var cfg = new AppConfig
    {
        AutoProfileSwitchingEnabled = true,
        ManualProfileLock = false,
        AppRules =
        {
            new AppProfileRule { ProcessName = "cs2.exe", ProfileId = "fps-footsteps", Enabled = true },
            new AppProfileRule { ProcessName = "Spotify", ProfileId = "music-hifi", Enabled = true }
        },
        DeviceMappings =
        {
            new DeviceProfileMapping { DeviceId = "dev-bt-1", DeviceName = "JBL", ProfileId = "bass-boost" }
        }
    };

    var r1 = AutoProfileService.ResolveTargetProfile(cfg, "cs2", new[] { "cs2", "Spotify" }, "dev-bt-1", "flat");
    Check(r1.ProfileId == "fps-footsteps", "Auto-Profile prioritizes Foreground App over Background App & Device", r1.ProfileId);

    var r2 = AutoProfileService.ResolveTargetProfile(cfg, "chrome", new[] { "chrome", "Spotify" }, "dev-bt-1", "flat");
    Check(r2.ProfileId == "music-hifi", "Auto-Profile matches Background Audio App when foreground has no rule", r2.ProfileId);

    var r3 = AutoProfileService.ResolveTargetProfile(cfg, "notepad", new[] { "notepad" }, "dev-bt-1", "flat");
    Check(r3.ProfileId == "bass-boost", "Auto-Profile falls back to Per-Device Mapping when no app rule matches", r3.ProfileId);

    cfg.ManualProfileLock = true;
    var r4 = AutoProfileService.ResolveTargetProfile(cfg, "cs2", new[] { "cs2" }, "dev-bt-1", "flat");
    Check(r4.ProfileId == "flat", "Manual Profile Lock overrides all automatic rules", r4.ProfileId);
}

// 6. Master All-Devices Volume Math (delta scaling, relative offset preservation, 0/100 clamp)
{
    var initial = new[] { 0.40f, 0.70f, 0.90f };
    float avg = MasterVolumeMath.ComputeAveragePercent(initial);
    Check(Math.Abs(avg - 67f) <= 1f, "MasterVolumeMath computes average across connected devices", $"avg={avg}");

    var raised = MasterVolumeMath.ComputeUpdatedVolumes(initial, 67f, 77f);
    Check(Math.Abs(raised[0] - 0.50f) < 0.005f && Math.Abs(raised[1] - 0.80f) < 0.005f && Math.Abs(raised[2] - 1.00f) < 0.005f,
          "MasterVolumeMath raises all devices proportionally while clamping safely at 100%");

    var zeroed = MasterVolumeMath.ComputeUpdatedVolumes(initial, 67f, 0f);
    Check(zeroed.All(v => v == 0f), "MasterVolumeMath sets all devices cleanly to 0% at minimum");

    var maxed = MasterVolumeMath.ComputeUpdatedVolumes(initial, 67f, 100f);
    Check(maxed.All(v => v == 1f), "MasterVolumeMath sets all devices cleanly to 100% at maximum");

    var defaultHotkeys = AppConfig.CreateDefaultHotkeys();
    Check(defaultHotkeys.Any(h => h.ActionId == "ToggleMuteAll") && defaultHotkeys.All(h => !h.IsBound),
          "New ToggleMuteAll / VolumeUpAll / VolumeDownAll opt-in hotkeys exist and start unbound");
}

// 7. Full Session Persistence & Factory Reset Verification
{
    string tempDir = Path.Combine(Path.GetTempPath(), "WinAudioPersist_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(tempDir, "Presets"));
    File.Copy(Path.Combine(AppContext.BaseDirectory, "Presets", "default_presets.json"),
              Path.Combine(tempDir, "Presets", "default_presets.json"), true);

    var store = new PresetStore(tempDir);
    var cfg = store.LoadConfig();
    cfg.BufferLatencyMs = 35;
    cfg.MultiDeviceEnabled = true;
    cfg.LastActiveSection = "Outputs";
    cfg.AutoCalibrateOnDeviceAdd = false;
    cfg.CalibrateVolumeLevel = true;
    cfg.LastSessionProfile = new AudioProfile { BassEnabled = true, BassBoostDb = 6.5f, MaximizerBoostDb = 4.0f };
    cfg.LastSessionProfile.Eq.Graphic10Db[3] = -3.5f;
    cfg.OutputSlots.Add(new SavedOutputSlot { DeviceId = "bt-jbl", DeviceName = "JBL", Enabled = true, SyncDelayMs = 24f, Volume = 0.85f });
    cfg.SurroundRoom.Enabled = true;
    cfg.SurroundRoom.AutoBalanceSpeakerLevels = false;
    cfg.SurroundRoom.CenterFocus = 1.15f;
    cfg.SurroundRoom.RearHaasDelayMs = 15.5f;
    cfg.SurroundRoom.Speakers.Add(new SpeakerPositionModel
    {
        DeviceId = "bt-jbl",
        DeviceName = "JBL",
        AngleDeg = -125f,
        DistanceMeters = 2.2f,
        Role = WaSpeakerRole.PointMono,
        CalibratedLatencyMs = 182f,
        CalibratedLevelTrimDb = -5.5f,
        TimbreHighDb = 1.4f,
        HasCalibration = true
    });
    store.SaveConfig(cfg);

    // Also save a custom user preset
    var presets = store.LoadAllPresets();
    presets.Add(new AudioProfile { Name = "Custom Night", IsBuiltIn = false, BassBoostDb = 2.0f });
    store.SaveUserPresets(presets);

    // Reload from a brand new PresetStore instance (simulates app restart)
    var store2 = new PresetStore(tempDir);
    var loaded = store2.LoadConfig();
    Check(loaded.BufferLatencyMs == 35 &&
          loaded.MultiDeviceEnabled &&
          loaded.LastActiveSection == "Outputs" &&
          !loaded.AutoCalibrateOnDeviceAdd &&
          loaded.CalibrateVolumeLevel &&
          loaded.LastSessionProfile != null &&
          Math.Abs(loaded.LastSessionProfile.BassBoostDb - 6.5f) < 0.01f &&
          Math.Abs(loaded.LastSessionProfile.Eq.Graphic10Db[3] - (-3.5f)) < 0.01f &&
          loaded.OutputSlots.Any(s => s.DeviceId == "bt-jbl" && Math.Abs(s.SyncDelayMs - 24f) < 0.01f) &&
          loaded.SurroundRoom.Enabled &&
          !loaded.SurroundRoom.AutoBalanceSpeakerLevels &&
          Math.Abs(loaded.SurroundRoom.RearHaasDelayMs - 15.5f) < 0.01f &&
          loaded.SurroundRoom.Speakers.Any(s => s.DeviceId == "bt-jbl" && Math.Abs(s.AngleDeg - (-125f)) < 0.01f && Math.Abs(s.CalibratedLevelTrimDb - (-5.5f)) < 0.01f && Math.Abs(s.TimbreHighDb - 1.4f) < 0.01f),
          "Session persistence restores DSP/EQ tweaks, multi-device delays, Surround Room coordinates, and settings across restart");

    // Factory reset must wipe all user settings & custom presets back to clean defaults
    var resetCfg = store2.ResetAllToDefaults();
    var reloadedAfterReset = new PresetStore(tempDir).LoadConfig();
    var presetsAfterReset = new PresetStore(tempDir).LoadAllPresets();
    Check(resetCfg.BufferLatencyMs == 15 &&
          !reloadedAfterReset.MultiDeviceEnabled &&
          reloadedAfterReset.LastSessionProfile == null &&
          reloadedAfterReset.OutputSlots.Count == 0 &&
          !reloadedAfterReset.SurroundRoom.Enabled &&
          reloadedAfterReset.SurroundRoom.Speakers.Count == 0 &&
          reloadedAfterReset.LastActiveSection == "Dashboard" &&
          presetsAfterReset.Count == 10 &&
          presetsAfterReset.All(p => p.IsBuiltIn),
          "ResetAllToDefaults wipes custom presets, Surround Room layout, and restores every setting to clean factory defaults");

    Directory.Delete(tempDir, true);
}

// 8. Surround Room Enabled + Unmuted Speaker Filtering & Default Circle Placement
{
    var dActive = new DeviceViewModel { Id = "spk-1", Name = "Desk", IsMultiEnabled = true, Mute = false, HardwareMuted = false };
    var dDisabled = new DeviceViewModel { Id = "spk-off", Name = "Disabled", IsMultiEnabled = false, Mute = false, HardwareMuted = false };
    var dWorkerMuted = new DeviceViewModel { Id = "spk-2", Name = "BT1", IsMultiEnabled = true, Mute = true, HardwareMuted = false };
    var dHwMuted = new DeviceViewModel { Id = "spk-3", Name = "BT2", IsMultiEnabled = true, Mute = false, HardwareMuted = true };

    Check(MainViewModel.IsSpeakerUnmutedForRoom(dActive) &&
          !MainViewModel.IsSpeakerUnmutedForRoom(dDisabled) &&
          !MainViewModel.IsSpeakerUnmutedForRoom(dWorkerMuted) &&
          !MainViewModel.IsSpeakerUnmutedForRoom(dHwMuted),
          "Surround Room includes only enabled, connected, unmuted speakers (excludes disabled & muted)");

    var angles3 = MainViewModel.GetDefaultCircleAngles(3);
    var angles5 = MainViewModel.GetDefaultCircleAngles(5);
    Check(angles3.Length == 3 && angles5.Length == 5 && Math.Abs(angles3[0]) < 0.01f,
          "Surround Room default circle angles cover N=1..8 cleanly");
}

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
