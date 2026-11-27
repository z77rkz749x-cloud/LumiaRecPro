using System;
using System.IO;
using System.Threading.Tasks;
using Windows.Storage.Streams;
using Windows.UI.Core;
using Windows.UI.Xaml.Controls;

namespace LumiaRecPro.Services
{
    public enum AudioCueKind
    {
        CountdownTick = 0,
        RecordStart = 1,
        RecordStop = 2,
        ShutterClick = 3
    }

    public sealed class AudioCueService
    {
        private MediaElement _player;
        private CoreDispatcher _dispatcher;
        private InMemoryRandomAccessStream _activeStream;

        public void AttachPlayer(MediaElement player, CoreDispatcher dispatcher)
        {
            _player = player;
            _dispatcher = dispatcher;
        }

        public async Task PlayCueAsync(AudioCueKind kind, bool enabled)
        {
            if (!enabled || _player == null || _dispatcher == null)
            {
                return;
            }

            try
            {
                byte[] wavBytes = SynthesizeWav(kind);
                await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                {
                    try
                    {
                        if (_activeStream != null)
                        {
                            _activeStream.Dispose();
                            _activeStream = null;
                        }

                        var stream = new InMemoryRandomAccessStream();
                        var writer = new DataWriter(stream.GetOutputStreamAt(0));
                        writer.WriteBytes(wavBytes);
                        await writer.StoreAsync();
                        await writer.FlushAsync();
                        writer.DetachStream();
                        writer.Dispose();

                        stream.Seek(0);
                        _activeStream = stream;
                        _player.Stop();
                        _player.Volume = 0.65;
                        _player.SetSource(stream, "audio/wav");
                        _player.Play();
                    }
                    catch
                    {
                        // Ignore audio focus errors during recording.
                    }
                });
            }
            catch
            {
                // Ignore dispatcher errors on shutdown.
            }
        }

        private static byte[] SynthesizeWav(AudioCueKind kind)
        {
            const int sampleRate = 22050;
            short[] samples;

            switch (kind)
            {
                case AudioCueKind.CountdownTick:
                    samples = GenerateTone(sampleRate, 880.0, 70, 0.35);
                    break;

                case AudioCueKind.RecordStart:
                    samples = ConcatTones(
                        GenerateTone(sampleRate, 784.0, 80, 0.38),
                        GenerateTone(sampleRate, 1174.66, 130, 0.42));
                    break;

                case AudioCueKind.RecordStop:
                    samples = ConcatTones(
                        GenerateTone(sampleRate, 880.0, 85, 0.38),
                        GenerateTone(sampleRate, 523.25, 145, 0.40));
                    break;

                case AudioCueKind.ShutterClick:
                    samples = GenerateClick(sampleRate, 45);
                    break;

                default:
                    samples = GenerateTone(sampleRate, 660.0, 60, 0.3);
                    break;
            }

            return EncodePcmWav(samples, sampleRate);
        }

        private static short[] GenerateTone(int sampleRate, double freqHz, int durationMs, double amplitude)
        {
            int count = (sampleRate * durationMs) / 1000;
            var samples = new short[count];
            int fadeSamples = Math.Max(1, Math.Min(count / 4, (sampleRate * 12) / 1000));

            for (int i = 0; i < count; i++)
            {
                double env = 1.0;
                if (i < fadeSamples)
                {
                    env = (double)i / fadeSamples;
                }
                else if (i > count - fadeSamples)
                {
                    env = (double)(count - i) / fadeSamples;
                }

                double angle = (2.0 * Math.PI * freqHz * i) / sampleRate;
                double val = Math.Sin(angle) * env * amplitude;
                samples[i] = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, val * short.MaxValue));
            }

            return samples;
        }

        private static short[] GenerateClick(int sampleRate, int durationMs)
        {
            int count = (sampleRate * durationMs) / 1000;
            var samples = new short[count];
            for (int i = 0; i < count; i++)
            {
                double decay = Math.Exp((-6.0 * i) / Math.Max(1, count));
                double wave = Math.Sin((2.0 * Math.PI * 1650.0 * i) / sampleRate) * 0.65
                            + Math.Sin((2.0 * Math.PI * 3100.0 * i) / sampleRate) * 0.35;
                double val = wave * decay * 0.48;
                samples[i] = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, val * short.MaxValue));
            }
            return samples;
        }

        private static short[] ConcatTones(short[] first, short[] second)
        {
            var combined = new short[first.Length + second.Length];
            Array.Copy(first, 0, combined, 0, first.Length);
            Array.Copy(second, 0, combined, first.Length, second.Length);
            return combined;
        }

        private static byte[] EncodePcmWav(short[] samples, int sampleRate)
        {
            int dataBytes = samples.Length * 2;
            using (var ms = new MemoryStream(44 + dataBytes))
            {
                using (var bw = new BinaryWriter(ms))
                {
                    bw.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
                    bw.Write(36 + dataBytes);
                    bw.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
                    bw.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
                    bw.Write(16);
                    bw.Write((short)1); // PCM
                    bw.Write((short)1); // Mono
                    bw.Write(sampleRate);
                    bw.Write(sampleRate * 2);
                    bw.Write((short)2);
                    bw.Write((short)16);
                    bw.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
                    bw.Write(dataBytes);
                    for (int i = 0; i < samples.Length; i++)
                    {
                        bw.Write(samples[i]);
                    }
                }
                return ms.ToArray();
            }
        }
    }
}
