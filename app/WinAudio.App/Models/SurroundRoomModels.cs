using System.ComponentModel;
using System.Runtime.CompilerServices;
using WinAudio.App.Interop;

namespace WinAudio.App.Models;

public sealed class SpeakerPositionModel
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public float AngleDeg { get; set; } = 0f;         // -180..+180 (0 = Front/North, -90 = Left, +90 = Right, 180 = Rear)
    public float DistanceMeters { get; set; } = 1.6f; // 0.4..4.0 m from Mic/Listener
    public WaSpeakerRole Role { get; set; } = WaSpeakerRole.PointMono;
    public float CalibratedLatencyMs { get; set; }
    public float CalibratedSplDb { get; set; } = -90f;
    public float CalibratedLevelTrimDb { get; set; }
    public float TimbreLowDb { get; set; }
    public float TimbreHighDb { get; set; }
    public float LastConfidence { get; set; }
    public bool HasCalibration { get; set; }
}

public sealed class SurroundRoomSettings
{
    public bool Enabled { get; set; }
    public WaUpmixMode UpmixMode { get; set; } = WaUpmixMode.Auto;
    public float CenterFocus { get; set; } = 0.85f;
    public float SurroundWidth { get; set; } = 0.90f;
    public float RearHaasDelayMs { get; set; } = 12.0f;
    public float LfeCrossoverHz { get; set; } = 100.0f;
    public bool AutoBalanceSpeakerLevels { get; set; } = true;
    public bool ApplyTimbreMatchingEq { get; set; } = true;
    public List<SpeakerPositionModel> Speakers { get; set; } = new();

    public WaSurroundRoomConfig ToNative(bool orbitTestEnabled) => new()
    {
        Enabled = Enabled ? 1 : 0,
        UpmixMode = (int)UpmixMode,
        CenterFocus = Math.Clamp(CenterFocus, 0f, 1.5f),
        SurroundWidth = Math.Clamp(SurroundWidth, 0f, 1.5f),
        RearHaasDelayMs = Math.Clamp(RearHaasDelayMs, 0f, 25f),
        LfeCrossoverHz = Math.Clamp(LfeCrossoverHz, 60f, 160f),
        OrbitTestEnabled = orbitTestEnabled ? 1 : 0,
        Reserved = 0
    };
}

public sealed class SpatialSlotRouting
{
    public bool UseSpatialMatrix { get; set; }
    public bool HighPassSatellite { get; set; }
    public float[] MixL { get; set; } = new float[EngineNative.SpatialChannels];
    public float[] MixR { get; set; } = new float[EngineNative.SpatialChannels];
    public float TimbreLowDb { get; set; }
    public float TimbreHighDb { get; set; }
}

public sealed class SurroundSpeakerViewModel : INotifyPropertyChanged
{
    private static readonly string[] StemNames = { "FL", "FR", "FC", "LFE", "SL", "SR", "BL", "BR" };

    private float _angleDeg;
    private float _distanceMeters = 1.6f;
    private WaSpeakerRole _role = WaSpeakerRole.PointMono;
    private bool _isSelected;
    private float _calibratedLatencyMs;
    private float _calibratedSplDb = -90f;
    private float _calibratedLevelTrimDb;
    private float _timbreLowDb;
    private float _timbreHighDb;
    private float _lastConfidence;
    private bool _hasCalibration;
    private float _liveEnergy01;
    private bool _highPassSatellite;

    public DeviceViewModel Device { get; }
    public string DeviceId => Device.Id;
    public string Name => Device.Name;
    public string TransportBadge => Device.TransportBadge;

    public float[] MixL { get; } = new float[EngineNative.SpatialChannels];
    public float[] MixR { get; } = new float[EngineNative.SpatialChannels];

    public SurroundSpeakerViewModel(DeviceViewModel device)
    {
        Device = device;
        Device.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DeviceViewModel.SyncDelayMs) or nameof(DeviceViewModel.Volume) or nameof(DeviceViewModel.VolumePercentText))
            {
                OnPropertyChanged(nameof(CalibrationSummary));
            }
        };
    }

    public string ShortName
    {
        get
        {
            string n = Device.Name;
            int paren = n.IndexOf('(');
            if (paren > 2)
            {
                int close = n.IndexOf(')', paren);
                if (close > paren + 1)
                {
                    string inner = n.Substring(paren + 1, close - paren - 1).Trim();
                    if (inner.Length >= 3 && !inner.Equals("Realtek(R) Audio", StringComparison.OrdinalIgnoreCase) &&
                        !inner.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase))
                    {
                        n = inner;
                    }
                    else
                    {
                        n = n[..paren].Trim();
                    }
                }
            }
            return n.Length > 18 ? n[..17] + "…" : n;
        }
    }

    public float AngleDeg
    {
        get => _angleDeg;
        set
        {
            float norm = NormalizeAngleDeg(value);
            if (Math.Abs(_angleDeg - norm) > 0.05f)
            {
                _angleDeg = norm;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PositionText));
                OnPropertyChanged(nameof(CompassLabel));
            }
        }
    }

    public float DistanceMeters
    {
        get => _distanceMeters;
        set
        {
            float clamped = Math.Clamp(value, 0.4f, 4.0f);
            if (Math.Abs(_distanceMeters - clamped) > 0.005f)
            {
                _distanceMeters = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PositionText));
            }
        }
    }

    public WaSpeakerRole Role
    {
        get => _role;
        set
        {
            if (_role != value)
            {
                _role = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RoleIndex));
                OnPropertyChanged(nameof(RoleLabel));
            }
        }
    }

    public int RoleIndex
    {
        get => (int)_role;
        set => Role = (WaSpeakerRole)Math.Clamp(value, 0, 3);
    }

    public string RoleLabel => Role switch
    {
        WaSpeakerRole.StereoPair => "Stereo Pair",
        WaSpeakerRole.SubwooferLfe => "Subwoofer (LFE)",
        WaSpeakerRole.SmallSatellite => "Small Satellite",
        _ => "Point Mono"
    };

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    public bool HighPassSatellite
    {
        get => _highPassSatellite;
        set { if (_highPassSatellite != value) { _highPassSatellite = value; OnPropertyChanged(); } }
    }

    public float CalibratedLatencyMs
    {
        get => _calibratedLatencyMs;
        set { if (Math.Abs(_calibratedLatencyMs - value) > 0.05f) { _calibratedLatencyMs = value; OnPropertyChanged(); OnPropertyChanged(nameof(CalibrationSummary)); } }
    }

    public float CalibratedSplDb
    {
        get => _calibratedSplDb;
        set { if (Math.Abs(_calibratedSplDb - value) > 0.05f) { _calibratedSplDb = value; OnPropertyChanged(); OnPropertyChanged(nameof(CalibrationSummary)); } }
    }

    public float CalibratedLevelTrimDb
    {
        get => _calibratedLevelTrimDb;
        set { if (Math.Abs(_calibratedLevelTrimDb - value) > 0.05f) { _calibratedLevelTrimDb = value; OnPropertyChanged(); OnPropertyChanged(nameof(CalibrationSummary)); } }
    }

    public float TimbreLowDb
    {
        get => _timbreLowDb;
        set { if (Math.Abs(_timbreLowDb - value) > 0.05f) { _timbreLowDb = Math.Clamp(value, -4f, 4f); OnPropertyChanged(); OnPropertyChanged(nameof(CalibrationSummary)); OnPropertyChanged(nameof(TimbreSummary)); } }
    }

    public float TimbreHighDb
    {
        get => _timbreHighDb;
        set { if (Math.Abs(_timbreHighDb - value) > 0.05f) { _timbreHighDb = Math.Clamp(value, -4f, 4f); OnPropertyChanged(); OnPropertyChanged(nameof(CalibrationSummary)); OnPropertyChanged(nameof(TimbreSummary)); } }
    }

    public float LastConfidence
    {
        get => _lastConfidence;
        set { if (Math.Abs(_lastConfidence - value) > 0.01f) { _lastConfidence = value; OnPropertyChanged(); OnPropertyChanged(nameof(CalibrationSummary)); } }
    }

    public bool HasCalibration
    {
        get => _hasCalibration;
        set { if (_hasCalibration != value) { _hasCalibration = value; OnPropertyChanged(); OnPropertyChanged(nameof(CalibrationSummary)); } }
    }

    public float LiveEnergy01
    {
        get => _liveEnergy01;
        set { if (Math.Abs(_liveEnergy01 - value) > 0.01f) { _liveEnergy01 = Math.Clamp(value, 0f, 1f); OnPropertyChanged(); } }
    }

    public string CompassLabel
    {
        get
        {
            float a = AngleDeg;
            if (Math.Abs(a) <= 18f) return "Front Center";
            if (a > 18f && a <= 65f) return "Front Right";
            if (a < -18f && a >= -65f) return "Front Left";
            if (a > 65f && a <= 115f) return "Side Right";
            if (a < -65f && a >= -115f) return "Side Left";
            if (a > 115f && a <= 162f) return "Rear Right";
            if (a < -115f && a >= -162f) return "Rear Left";
            return "Rear Center";
        }
    }

    public string PositionText => $"{CompassLabel} ({AngleDeg:+0;-0;0}°) • {DistanceMeters:0.0} m";

    public string TimbreSummary =>
        $"Low {TimbreLowDb:+0.0;-0.0;0.0} dB • High {TimbreHighDb:+0.0;-0.0;0.0} dB";

    public string CalibrationSummary => HasCalibration
        ? $"Acoustic {CalibratedLatencyMs:0} ms → Sync +{Device.SyncDelayMs:0} ms • SPL {CalibratedSplDb:0.0} dB → Level {CalibratedLevelTrimDb:+0.0;-0.0;0.0} dB ({Device.VolumePercentText}) • {TimbreSummary} ({Math.Round(LastConfidence * 100)}%)"
        : $"Not yet calibrated • Sync +{Device.SyncDelayMs:0} ms • Vol {Device.VolumePercentText}";

    public string DominantStemsSummary
    {
        get
        {
            var pairs = new List<(string stem, float gain)>();
            for (int c = 0; c < EngineNative.SpatialChannels; c++)
            {
                float g = MathF.Sqrt(0.5f * (MixL[c] * MixL[c] + MixR[c] * MixR[c]));
                if (g >= 0.08f) pairs.Add((StemNames[c], g));
            }
            if (pairs.Count == 0) return "Standby";
            return string.Join(" • ", pairs.OrderByDescending(p => p.gain).Take(4).Select(p => $"{p.stem} {Math.Round(p.gain * 100)}%"));
        }
    }

    public void ApplyVbapMatrix(WaSpeakerVbapMatrix mat)
    {
        if (mat.MixL != null) Array.Copy(mat.MixL, MixL, Math.Min(MixL.Length, mat.MixL.Length));
        if (mat.MixR != null) Array.Copy(mat.MixR, MixR, Math.Min(MixR.Length, mat.MixR.Length));
        HighPassSatellite = mat.HighPassSatellite != 0;
        OnPropertyChanged(nameof(DominantStemsSummary));
    }

    public SpeakerPositionModel ToSavedModel() => new()
    {
        DeviceId = DeviceId,
        DeviceName = Name,
        AngleDeg = AngleDeg,
        DistanceMeters = DistanceMeters,
        Role = Role,
        CalibratedLatencyMs = CalibratedLatencyMs,
        CalibratedSplDb = CalibratedSplDb,
        CalibratedLevelTrimDb = CalibratedLevelTrimDb,
        TimbreLowDb = TimbreLowDb,
        TimbreHighDb = TimbreHighDb,
        LastConfidence = LastConfidence,
        HasCalibration = HasCalibration
    };

    public static float NormalizeAngleDeg(float deg)
    {
        while (deg > 180f) deg -= 360f;
        while (deg <= -180f) deg += 360f;
        return deg;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
