using System;

namespace RainWorldDesktopPet.Audio
{
    /// <summary>
    /// Linux stand-in for the WinMM WaveOutMixer (same API as the engine uses). Silent for now:
    /// voices are accepted and dropped. Stage 5 of issue #1 replaces this with a real output
    /// (PipeWire/SDL) that calls WaveOutVoice.MixInto like the Windows mixer thread does.
    /// </summary>
    internal sealed class WaveOutMixer : IDisposable
    {
        internal const int OutputSampleRate = 48000;
        internal const int OutputChannels = 2;

        internal WaveOutMixer(double masterGain) { }

        internal int DeviceCount { get { return 0; } }
        internal long RenderedBufferCount { get { return 0; } }
        internal int PeakActiveVoiceCount { get { return 0; } }
        internal double MaximumRenderMilliseconds { get { return 0.0; } }
        internal string LastError { get { return "audio output is not implemented on Linux yet"; } }
        internal int ActiveVoiceCount { get { return 0; } }

        internal void AddVoice(WaveOutVoice voice) { }
        internal void BeginStop(WaveOutVoice voice, int milliseconds) { }
        internal void SetMasterGain(double value) { }
        internal void StopAll() { }
        public void Dispose() { }
    }
}
