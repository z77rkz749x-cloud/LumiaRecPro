using System;

namespace LumiaRecPro.Models
{
    public enum RecorderState
    {
        Idle = 0,
        Countdown = 1,
        Recording = 2,
        Stopping = 3,
        Encoding = 4,
        Error = 5
    }

    public sealed class CaptureTelemetry
    {
        public RecorderState State { get; set; }
        public TimeSpan Elapsed { get; set; }
        public int FrameCount { get; set; }
        public double EffectiveFps { get; set; }
        public double BufferMegabytes { get; set; }
        public bool IsAudioRecording { get; set; }
        public bool IsBackgroundActive { get; set; }
        public int CountdownRemaining { get; set; }
        public double EncodingProgress { get; set; }
        public string ActiveResolutionText { get; set; }
        public string EngineTierText { get; set; }
        public string StatusMessage { get; set; }
    }

    public sealed class DiagnosticResult
    {
        public bool TelnetConnected { get; set; }
        public bool ScreenCaptureFound { get; set; }
        public bool NativeEngineBundled { get; set; }
        public string ResolvedHost { get; set; }
        public int ResolvedPort { get; set; }
        public string ResolvedScreenCapturePath { get; set; }
        public string PackageFamilyName { get; set; }
        public string LoopbackCommand { get; set; }
        public string Details { get; set; }
        public string ErrorMessage { get; set; }
    }

    public sealed class FrameTimestampEntry
    {
        public string FileName { get; set; }
        public double TimestampSeconds { get; set; }
    }
}
