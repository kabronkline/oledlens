namespace OledLens.Models;

/// <summary>
/// Real-time framing and focus telemetry streamed from the In-App Guided iPhone Camera HUD.
/// </summary>
public sealed class PhoneAlignmentTelemetry
{
    public bool IsConnected { get; set; }
    public bool IsAligned { get; set; }
    public bool FrameOk { get; set; }
    public bool DistanceOk { get; set; }
    public bool LevelOk { get; set; }
    public bool FocusOk { get; set; }
    public bool SteadyOk { get; set; }
    public int CornersFound { get; set; }
    public double FillPercent { get; set; }
    public double TiltDegrees { get; set; }
    public double Sharpness { get; set; }
    public string GuidanceText { get; set; } = string.Empty;
    public string ActiveLens { get; set; } = string.Empty;
    public bool IsRecording { get; set; }
    public string? PreviewJpegBase64 { get; set; }
}
