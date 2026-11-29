using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using WinAudio.App.Interop;
using WinAudio.App.Models;

namespace WinAudio.App.Controls;

// High-DPI Interactive 2D N-Speaker Surround Room Map centered on the Microphone / Listener (0, 0).
// Uses frozen Brushes/Pens and cached FormattedText labels for ultra-low UI CPU usage.
public sealed class SurroundRoomCanvas : FrameworkElement
{
    public const double MaxDistanceMeters = 4.0;
    private const double SpeakerHitRadius = 26.0;

    // Canonical 5.1/7.1 ghost direction markers around the listener (0 deg = Front/North)
    private static readonly (string label, double angleDeg, int stemIdx)[] GhostGuides =
    {
        ("FC", 0.0, 2),
        ("FR", 30.0, 1),
        ("SR", 90.0, 5),
        ("BR", 135.0, 7),
        ("BL", -135.0, 6),
        ("SL", -90.0, 4),
        ("FL", -30.0, 0)
    };

    private static readonly double[] DistanceRingsM = { 1.0, 2.0, 3.0, 4.0 };

    // Frozen static drawing resources (zero per-frame allocations)
    private static readonly RadialGradientBrush BgBrush = Freeze(new RadialGradientBrush(
        Color.FromRgb(20, 30, 48), Color.FromRgb(10, 14, 23)));
    private static readonly Pen BorderPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(42, 54, 76))), 1.2));
    private static readonly Pen RingPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(52, 148, 163, 184))), 1.0));
    private static readonly Pen OuterRingPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(95, 56, 189, 248))), 1.2));
    private static readonly Pen CrosshairPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(40, 148, 163, 184))), 1.0)
    {
        DashStyle = DashStyles.Dash
    });
    private static readonly Pen TetherPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(145, 56, 189, 248))), 1.4)
    {
        DashStyle = DashStyles.Dot
    });
    private static readonly Pen StereoWingPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(190, 52, 211, 153))), 2.0));

    private static readonly SolidColorBrush LabelMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(100, 116, 139)));
    private static readonly SolidColorBrush GhostLabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(148, 163, 184)));
    private static readonly SolidColorBrush GhostDotBrush = Freeze(new SolidColorBrush(Color.FromArgb(80, 148, 163, 184)));
    private static readonly SolidColorBrush GhostHotBrush = Freeze(new SolidColorBrush(Color.FromArgb(200, 56, 189, 248)));

    private static readonly SolidColorBrush MicFillReady = Freeze(new SolidColorBrush(Color.FromRgb(124, 58, 237)));
    private static readonly SolidColorBrush MicFillNoMic = Freeze(new SolidColorBrush(Color.FromRgb(71, 85, 105)));
    private static readonly SolidColorBrush MicGlowReady = Freeze(new SolidColorBrush(Color.FromArgb(55, 167, 139, 250)));
    private static readonly SolidColorBrush MicConeBrush = Freeze(new SolidColorBrush(Color.FromArgb(42, 167, 139, 250)));
    private static readonly Pen MicRingPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(221, 214, 254))), 1.8));

    private static readonly SolidColorBrush RoleMonoBrush = Freeze(new SolidColorBrush(Color.FromRgb(14, 165, 233)));
    private static readonly SolidColorBrush RoleStereoBrush = Freeze(new SolidColorBrush(Color.FromRgb(16, 185, 129)));
    private static readonly SolidColorBrush RoleSatBrush = Freeze(new SolidColorBrush(Color.FromRgb(139, 92, 246)));
    private static readonly SolidColorBrush RoleSubBrush = Freeze(new SolidColorBrush(Color.FromRgb(245, 158, 11)));

    private static readonly SolidColorBrush HaloCyanBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 56, 189, 248)));
    private static readonly SolidColorBrush HaloGreenBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 16, 185, 129)));
    private static readonly SolidColorBrush HaloVioletBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 167, 139, 250)));
    private static readonly SolidColorBrush HaloAmberBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 245, 158, 11)));
    private static readonly SolidColorBrush SoloGlowBrush = Freeze(new SolidColorBrush(Color.FromArgb(95, 16, 185, 129)));
    private static readonly Pen SoloRingPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(52, 211, 153))), 3.0));
    private static readonly SolidColorBrush DimmedNodeBrush = Freeze(new SolidColorBrush(Color.FromRgb(51, 65, 85)));
    private static readonly SolidColorBrush SoloBadgeBg = Freeze(new SolidColorBrush(Color.FromRgb(6, 95, 70)));
    private static readonly Pen SoloBadgePen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(52, 211, 153))), 1.2));

    private static readonly Pen SelectedPen = Freeze(new Pen(Brushes.White, 2.4));
    private static readonly Pen HoverPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(226, 232, 240))), 1.8));
    private static readonly Pen IdleNodePen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(203, 213, 225))), 1.2));

    private static readonly SolidColorBrush PillBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(220, 15, 23, 42)));
    private static readonly Pen PillBorderPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(51, 65, 85))), 1.0));
    private static readonly SolidColorBrush TextWhiteBrush = Freeze(new SolidColorBrush(Color.FromRgb(241, 245, 249)));
    private static readonly SolidColorBrush TextSubBrush = Freeze(new SolidColorBrush(Color.FromRgb(148, 163, 184)));

    private static readonly SolidColorBrush OrbitBeamFill = Freeze(new SolidColorBrush(Color.FromArgb(50, 56, 189, 248)));
    private static readonly Pen OrbitBeamPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248))), 2.2));
    private static readonly SolidColorBrush OrbitDotBrush = Freeze(new SolidColorBrush(Color.FromRgb(125, 211, 252)));

    private static readonly Typeface UiTypeface = new("Segoe UI");
    private static readonly Typeface BoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private static T Freeze<T>(T obj) where T : Freezable { obj.Freeze(); return obj; }

    private IReadOnlyList<SurroundSpeakerViewModel> _speakers = Array.Empty<SurroundSpeakerViewModel>();
    private readonly float[] _spatialDb = new float[EngineNative.SpatialChannels];
    private float _orbitAngleDeg;
    private bool _orbitTestEnabled;
    private bool _surroundEnabled;
    private bool _hasMicrophone;

    private SurroundSpeakerViewModel? _draggingSpeaker;
    private SurroundSpeakerViewModel? _soloSpeaker;
    private string? _externalSoloDeviceId;
    private SurroundSpeakerViewModel? _hoveredSpeaker;

    private double _cachedDpi;
    private FormattedText[]? _cachedRingLabels;
    private FormattedText[]? _cachedGhostLabels;
    private FormattedText? _cachedFrontLabel;
    private FormattedText? _cachedRearLabel;
    private FormattedText? _cachedLeftLabel;
    private FormattedText? _cachedRightLabel;
    private FormattedText? _cachedMicLabel;

    public event Action<SurroundSpeakerViewModel>? SpeakerSelected;
    public event Action<SurroundSpeakerViewModel, float, float>? SpeakerMoved;
    public event Action? DragCompleted;
    public event Action<SurroundSpeakerViewModel>? SpeakerSoloStarted;
    public event Action? SpeakerSoloEnded;

    public SurroundRoomCanvas()
    {
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        Array.Fill(_spatialDb, -90f);
    }

    public void SetSpeakers(IReadOnlyList<SurroundSpeakerViewModel> speakers)
    {
        _speakers = speakers;
        if (IsVisible) InvalidateVisual();
    }

    public void SetSoloDeviceId(string? deviceId)
    {
        if (string.Equals(_externalSoloDeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) return;
        _externalSoloDeviceId = deviceId;
        if (IsVisible) InvalidateVisual();
    }

    public void UpdateLiveTelemetry(float[]? spatialChannelDb, float orbitAngleDeg, bool orbitTestEnabled, bool surroundEnabled, bool hasMic)
    {
        bool changed = (_orbitTestEnabled != orbitTestEnabled) ||
                       (_surroundEnabled != surroundEnabled) ||
                       (_hasMicrophone != hasMic) ||
                       (orbitTestEnabled && Math.Abs(_orbitAngleDeg - orbitAngleDeg) > 0.4f);

        _orbitAngleDeg = orbitAngleDeg;
        _orbitTestEnabled = orbitTestEnabled;
        _surroundEnabled = surroundEnabled;
        _hasMicrophone = hasMic;

        if (spatialChannelDb != null && spatialChannelDb.Length == _spatialDb.Length)
        {
            for (int i = 0; i < _spatialDb.Length; i++)
            {
                if (Math.Abs(_spatialDb[i] - spatialChannelDb[i]) > 0.6f) changed = true;
                _spatialDb[i] = spatialChannelDb[i];
            }
        }

        if (changed && IsVisible) InvalidateVisual();
    }

    private void GetRoomGeometry(out double cx, out double cy, out double radius)
    {
        cx = ActualWidth * 0.5;
        cy = ActualHeight * 0.5;
        radius = Math.Max(40.0, Math.Min(ActualWidth, ActualHeight) * 0.42);
    }

    private Point PolarToCanvas(float angleDeg, float distanceMeters, double cx, double cy, double radius)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double normR = Math.Clamp(distanceMeters / MaxDistanceMeters, 0.08, 1.0) * radius;
        return new Point(cx + Math.Sin(rad) * normR, cy - Math.Cos(rad) * normR);
    }

    private (float angleDeg, float distanceMeters) CanvasToPolar(Point pt, double cx, double cy, double radius)
    {
        double dx = pt.X - cx;
        double dy = cy - pt.Y; // North is +Y
        double distPx = Math.Sqrt(dx * dx + dy * dy);
        double distM = Math.Clamp((distPx / radius) * MaxDistanceMeters, 0.4, MaxDistanceMeters);
        double angle = Math.Atan2(dx, dy) * 180.0 / Math.PI;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            angle = Math.Round(angle / 15.0) * 15.0;
        }
        return (SurroundSpeakerViewModel.NormalizeAngleDeg((float)angle), (float)Math.Round(distM, 2));
    }

    private void EnsureCachedLabels(double dpi)
    {
        if (_cachedRingLabels != null && Math.Abs(_cachedDpi - dpi) < 0.01) return;
        _cachedDpi = dpi;

        _cachedRingLabels = new FormattedText[DistanceRingsM.Length];
        for (int i = 0; i < DistanceRingsM.Length; i++)
        {
            _cachedRingLabels[i] = MakeText($"{DistanceRingsM[i]:0} m", 9.5, LabelMutedBrush, UiTypeface, dpi);
        }

        _cachedGhostLabels = new FormattedText[GhostGuides.Length];
        for (int i = 0; i < GhostGuides.Length; i++)
        {
            _cachedGhostLabels[i] = MakeText(GhostGuides[i].label, 10.0, GhostLabelBrush, BoldTypeface, dpi);
        }

        _cachedFrontLabel = MakeText("FRONT (0°)", 10.5, GhostHotBrush, BoldTypeface, dpi);
        _cachedRearLabel = MakeText("REAR (180°)", 10.0, LabelMutedBrush, BoldTypeface, dpi);
        _cachedLeftLabel = MakeText("L (-90°)", 10.0, LabelMutedBrush, BoldTypeface, dpi);
        _cachedRightLabel = MakeText("R (+90°)", 10.0, LabelMutedBrush, BoldTypeface, dpi);
        _cachedMicLabel = MakeText("MIC", 9.5, TextWhiteBrush, BoldTypeface, dpi);
    }

    private static FormattedText MakeText(string text, double size, Brush brush, Typeface tf, double dpi) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, brush, dpi);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 80 || h < 80) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        EnsureCachedLabels(dpi);
        GetRoomGeometry(out double cx, out double cy, out double radius);
        var center = new Point(cx, cy);

        // 1. Background room radar surface
        dc.DrawRoundedRectangle(BgBrush, BorderPen, new Rect(0.5, 0.5, w - 1, h - 1), 10, 10);

        // 2. Concentric distance rings (1m .. 4m)
        for (int i = 0; i < DistanceRingsM.Length; i++)
        {
            double r = (DistanceRingsM[i] / MaxDistanceMeters) * radius;
            dc.DrawEllipse(null, i == DistanceRingsM.Length - 1 ? OuterRingPen : RingPen, center, r, r);
            if (_cachedRingLabels != null)
            {
                dc.DrawText(_cachedRingLabels[i], new Point(cx + 4, cy - r + 2));
            }
        }

        // 3. Cardinal crosshairs & compass labels
        dc.DrawLine(CrosshairPen, new Point(cx, cy - radius), new Point(cx, cy + radius));
        dc.DrawLine(CrosshairPen, new Point(cx - radius, cy), new Point(cx + radius, cy));

        if (_cachedFrontLabel != null)
            dc.DrawText(_cachedFrontLabel, new Point(cx - _cachedFrontLabel.Width * 0.5, Math.Max(6, cy - radius - 20)));
        if (_cachedRearLabel != null)
            dc.DrawText(_cachedRearLabel, new Point(cx - _cachedRearLabel.Width * 0.5, Math.Min(h - 18, cy + radius + 5)));
        if (_cachedLeftLabel != null)
            dc.DrawText(_cachedLeftLabel, new Point(Math.Max(8, cx - radius - _cachedLeftLabel.Width - 6), cy - _cachedLeftLabel.Height * 0.5));
        if (_cachedRightLabel != null)
            dc.DrawText(_cachedRightLabel, new Point(Math.Min(w - _cachedRightLabel.Width - 8, cx + radius + 6), cy - _cachedRightLabel.Height * 0.5));

        // 4. 5.1/7.1 canonical ghost reference markers (light up with live spatial stem energy!)
        for (int i = 0; i < GhostGuides.Length; i++)
        {
            var g = GhostGuides[i];
            var pt = PolarToCanvas((float)g.angleDeg, 3.45f, cx, cy, radius);
            float db = _surroundEnabled ? _spatialDb[g.stemIdx] : -90f;
            double energy = Math.Clamp((db + 60.0) / 54.0, 0.0, 1.0);
            double dotR = 3.0 + energy * 5.0;
            dc.DrawEllipse(energy > 0.12 ? GhostHotBrush : GhostDotBrush, null, pt, dotR, dotR);
            if (_cachedGhostLabels != null)
            {
                var lbl = _cachedGhostLabels[i];
                dc.DrawText(lbl, new Point(pt.X - lbl.Width * 0.5, pt.Y + 6));
            }
        }

        // 5. Animated 360-degree Orbit Sound Test radar sweep
        if (_orbitTestEnabled && _surroundEnabled)
        {
            double rad = _orbitAngleDeg * Math.PI / 180.0;
            double trailRad = (_orbitAngleDeg - 28.0) * Math.PI / 180.0;
            var tip = new Point(cx + Math.Sin(rad) * radius, cy - Math.Cos(rad) * radius);
            var trailTip = new Point(cx + Math.Sin(trailRad) * radius, cy - Math.Cos(trailRad) * radius);

            var sector = new StreamGeometry();
            using (var ctx = sector.Open())
            {
                ctx.BeginFigure(center, true, true);
                ctx.LineTo(trailTip, true, false);
                ctx.ArcTo(tip, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            }
            sector.Freeze();
            dc.DrawGeometry(OrbitBeamFill, null, sector);
            dc.DrawLine(OrbitBeamPen, center, tip);
            dc.DrawEllipse(OrbitDotBrush, null, tip, 5.5, 5.5);
        }

        // 6. Central Microphone / Listener node at (0, 0) with forward-facing listening cone
        var cone = new StreamGeometry();
        using (var ctx = cone.Open())
        {
            double coneR = Math.Min(48.0, radius * 0.30);
            var leftPt = new Point(cx + Math.Sin(-0.42) * coneR, cy - Math.Cos(-0.42) * coneR);
            var rightPt = new Point(cx + Math.Sin(0.42) * coneR, cy - Math.Cos(0.42) * coneR);
            ctx.BeginFigure(center, true, true);
            ctx.LineTo(leftPt, false, false);
            ctx.ArcTo(rightPt, new Size(coneR, coneR), 0, false, SweepDirection.Clockwise, false, false);
        }
        cone.Freeze();
        dc.DrawGeometry(MicConeBrush, null, cone);

        dc.DrawEllipse(_hasMicrophone ? MicGlowReady : null, null, center, 26, 26);
        dc.DrawEllipse(_hasMicrophone ? MicFillReady : MicFillNoMic, MicRingPen, center, 16, 16);
        if (_cachedMicLabel != null)
        {
            dc.DrawText(_cachedMicLabel, new Point(cx - _cachedMicLabel.Width * 0.5, cy - _cachedMicLabel.Height * 0.5));
        }

        // 7. Empty-state prompt if all speakers are muted or disconnected
        if (_speakers.Count == 0)
        {
            var emptyTxt = MakeText("No unmuted connected speakers to position.\nUnmute at least 1 speaker to place it around the Mic.", 12.0, TextSubBrush, UiTypeface, dpi);
            emptyTxt.TextAlignment = TextAlignment.Center;
            dc.DrawText(emptyTxt, new Point(cx - emptyTxt.Width * 0.5, cy + 38));
            return;
        }

        // 8. Connected, enabled, unmuted speaker nodes
        string? activeSoloId = _soloSpeaker?.DeviceId ?? _externalSoloDeviceId;
        bool isAnySolo = !string.IsNullOrWhiteSpace(activeSoloId);
        foreach (var spk in _speakers)
        {
            var pos = PolarToCanvas(spk.AngleDeg, spk.DistanceMeters, cx, cy, radius);
            bool isSolo = isAnySolo && spk.DeviceId.Equals(activeSoloId, StringComparison.OrdinalIgnoreCase);
            bool isDimmedBySolo = isAnySolo && !isSolo;
            bool isSelected = spk.IsSelected || ReferenceEquals(spk, _draggingSpeaker);
            bool isHovered = ReferenceEquals(spk, _hoveredSpeaker);

            if (isSelected || isHovered || isSolo)
            {
                dc.DrawLine(TetherPen, center, pos);
            }

            var (nodeBrush, haloBrush, glyph) = spk.Role switch
            {
                WaSpeakerRole.StereoPair => (RoleStereoBrush, HaloGreenBrush, "L/R"),
                WaSpeakerRole.SmallSatellite => (RoleSatBrush, HaloVioletBrush, "SAT"),
                WaSpeakerRole.SubwooferLfe => (RoleSubBrush, HaloAmberBrush, "SUB"),
                _ => (RoleMonoBrush, HaloCyanBrush, "SPK")
            };

            if (isSolo)
            {
                dc.DrawEllipse(SoloGlowBrush, SoloRingPen, pos, 30.0, 30.0);
            }
            else if (!isDimmedBySolo && (spk.LiveEnergy01 > 0.04f || isSelected))
            {
                double haloR = 19.0 + spk.LiveEnergy01 * 18.0;
                dc.DrawEllipse(haloBrush, null, pos, haloR, haloR);
            }

            // Stereo Pair visual L/R wing ticks perpendicular to listener line
            if (spk.Role == WaSpeakerRole.StereoPair && !isDimmedBySolo)
            {
                double rad = spk.AngleDeg * Math.PI / 180.0;
                double tx = Math.Cos(rad);
                double ty = Math.Sin(rad);
                dc.DrawLine(StereoWingPen, new Point(pos.X - tx * 22, pos.Y - ty * 22), new Point(pos.X + tx * 22, pos.Y + ty * 22));
            }

            double nodeR = isSolo ? 19.0 : (isSelected ? 17.5 : (isHovered ? 16.5 : 15.0));
            Pen outline = isSolo ? SoloRingPen : (isSelected ? SelectedPen : (isHovered ? HoverPen : IdleNodePen));
            dc.DrawEllipse(isDimmedBySolo ? DimmedNodeBrush : nodeBrush, outline, pos, nodeR, nodeR);

            var glyphTxt = MakeText(isSolo ? "SOLO" : (isDimmedBySolo ? "MUTE" : glyph), 8.0, isDimmedBySolo ? TextSubBrush : TextWhiteBrush, BoldTypeface, dpi);
            dc.DrawText(glyphTxt, new Point(pos.X - glyphTxt.Width * 0.5, pos.Y - glyphTxt.Height * 0.5));

            // Compact dark label pill below speaker node
            string line1 = spk.ShortName;
            string line2 = isSolo
                ? $"SOLO • {spk.AngleDeg:+0;-0;0}° • {spk.DistanceMeters:0.0}m"
                : $"{spk.AngleDeg:+0;-0;0}° • {spk.DistanceMeters:0.0}m";
            var t1 = MakeText(line1, 10.5, isDimmedBySolo ? TextSubBrush : TextWhiteBrush, BoldTypeface, dpi);
            var t2 = MakeText(line2, 9.0, isSolo ? TextWhiteBrush : TextSubBrush, UiTypeface, dpi);

            double pillW = Math.Max(t1.Width, t2.Width) + 14;
            double pillH = t1.Height + t2.Height + 6;
            double pillX = Math.Clamp(pos.X - pillW * 0.5, 4, w - pillW - 4);
            double pillY = pos.Y + nodeR + 5;
            if (pillY + pillH > h - 4) pillY = pos.Y - nodeR - pillH - 5;

            dc.DrawRoundedRectangle(isSolo ? SoloBadgeBg : PillBgBrush, isSolo ? SoloBadgePen : (isSelected ? SelectedPen : PillBorderPen), new Rect(pillX, pillY, pillW, pillH), 6, 6);
            dc.DrawText(t1, new Point(pillX + (pillW - t1.Width) * 0.5, pillY + 3));
            dc.DrawText(t2, new Point(pillX + (pillW - t2.Width) * 0.5, pillY + 3 + t1.Height));
        }
    }

    private SurroundSpeakerViewModel? HitTestSpeaker(Point pt)
    {
        GetRoomGeometry(out double cx, out double cy, out double radius);
        SurroundSpeakerViewModel? best = null;
        double bestDist = SpeakerHitRadius;

        foreach (var spk in _speakers)
        {
            var pos = PolarToCanvas(spk.AngleDeg, spk.DistanceMeters, cx, cy, radius);
            double d = Math.Sqrt((pt.X - pos.X) * (pt.X - pos.X) + (pt.Y - pos.Y) * (pt.Y - pos.Y));
            if (d <= bestDist)
            {
                bestDist = d;
                best = spk;
            }
        }
        return best;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var pt = e.GetPosition(this);
        var hit = HitTestSpeaker(pt);
        if (hit != null)
        {
            _draggingSpeaker = hit;
            _soloSpeaker = hit;
            CaptureMouse();
            SpeakerSelected?.Invoke(hit);
            SpeakerSoloStarted?.Invoke(hit);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);

        if (_draggingSpeaker != null && e.LeftButton == MouseButtonState.Pressed)
        {
            GetRoomGeometry(out double cx, out double cy, out double radius);
            var (angleDeg, distM) = CanvasToPolar(pt, cx, cy, radius);
            SpeakerMoved?.Invoke(_draggingSpeaker, angleDeg, distM);
            InvalidateVisual();
            return;
        }

        var hit = HitTestSpeaker(pt);
        if (!ReferenceEquals(hit, _hoveredSpeaker))
        {
            _hoveredSpeaker = hit;
            Cursor = hit != null ? Cursors.SizeAll : Cursors.Arrow;
            InvalidateVisual();
        }
    }

    private void EndInteractionAndSolo()
    {
        bool wasDragging = _draggingSpeaker != null;
        bool wasSolo = _soloSpeaker != null;
        _draggingSpeaker = null;
        _soloSpeaker = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (wasSolo) SpeakerSoloEnded?.Invoke();
        if (wasDragging) DragCompleted?.Invoke();
        if (wasSolo || wasDragging) InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndInteractionAndSolo();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        EndInteractionAndSolo();
    }
}
