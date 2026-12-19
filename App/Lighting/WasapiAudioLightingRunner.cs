using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace OmenSuperHub.App.Lighting
{
    internal sealed class AudioSignalAnalyzer
    {
        private float[] lowPassState = new float[0];

        public AudioLevelFrame Analyze(float[] samples, int sampleCount, int sampleRate, int channels,
            long sequence, DateTime timestampUtc, AudioLightingSettings settings)
        {
            if (samples == null)
                throw new ArgumentNullException("samples");
            if (settings == null)
                throw new ArgumentNullException("settings");
            if (sampleRate <= 0 || channels <= 0)
                throw new ArgumentOutOfRangeException("sampleRate");
            sampleCount = Math.Max(0, Math.Min(sampleCount, samples.Length));
            if (lowPassState.Length != channels)
                lowPassState = new float[channels];

            double lowSquared = 0;
            double highSquared = 0;
            int values = 0;
            double alpha = 1.0 - Math.Exp(-2.0 * Math.PI * settings.LowFrequencyHz / sampleRate);
            for (int i = 0; i < sampleCount; i++)
            {
                int channel = i % channels;
                float sample = samples[i];
                lowPassState[channel] += (float)(alpha * (sample - lowPassState[channel]));
                float low = lowPassState[channel];
                float high = sample - low;
                lowSquared += low * low;
                highSquared += high * high;
                values++;
            }
            if (values == 0)
                return new AudioLevelFrame(sequence, timestampUtc, 0, 0);

            double lowLevel = Normalize(Math.Sqrt(lowSquared / values), settings);
            double highLevel = Normalize(Math.Sqrt(highSquared / values), settings);
            return new AudioLevelFrame(sequence, timestampUtc, lowLevel, highLevel);
        }

        private static double Normalize(double value, AudioLightingSettings settings)
        {
            if (value < settings.Threshold)
                return 0;
            return Math.Max(0, Math.Min(1, (value - settings.Threshold) * settings.Gain));
        }
    }

    internal interface IAudioLightingSink
    {
        Task<LightingResult> ApplyAudioLevelAsync(int innerBrightness, int outerBrightness, System.Collections.Generic.IList<RgbColor> colors);
    }

    internal interface IAudioLightingRunner : IDisposable
    {
        bool IsRunning { get; }
        Task<LightingResult> StartAsync();
        Task StopAsync();
    }

    internal sealed class WasapiAudioLightingRunner : IAudioLightingRunner
    {
        private readonly IAudioLightingSink adapter;
        private readonly AudioLightingSettings settings;
        private readonly AudioSignalAnalyzer analyzer = new AudioSignalAnalyzer();
        private readonly object frameSync = new object();
        private WasapiLoopbackCapture capture;
        private Timer timer;
        private AudioLevelFrame latestFrame;
        private long sequence;
        private long consumedSequence;
        private double lowLevel;
        private double highLevel;
        private int frameInFlight;
        private int running;

        public WasapiAudioLightingRunner(IAudioLightingSink adapter, AudioLightingSettings settings)
        {
            this.adapter = adapter ?? throw new ArgumentNullException("adapter");
            this.settings = settings ?? throw new ArgumentNullException("settings");
        }

        public bool IsRunning { get { return Volatile.Read(ref running) == 1; } }

        public Task<LightingResult> StartAsync()
        {
            if (IsRunning)
                return Task.FromResult(LightingResult.Ok("音频灯效已经在运行。"));
            return Task.Run(() =>
            {
                try
                {
                    MMDevice device = null;
                    if (!string.IsNullOrWhiteSpace(settings.OutputDeviceId))
                    {
                        using (MMDeviceEnumerator enumerator = new MMDeviceEnumerator())
                        {
                            device = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                                .FirstOrDefault(d => string.Equals(d.ID, settings.OutputDeviceId, StringComparison.Ordinal));
                        }
                        if (device == null)
                            return LightingResult.Fail("配置的默认输出设备已不可用，请重新选择音频源。");
                    }

                    capture = device == null ? new WasapiLoopbackCapture() : new WasapiLoopbackCapture(device);
                    capture.DataAvailable += Capture_DataAvailable;
                    capture.RecordingStopped += Capture_RecordingStopped;
                    capture.StartRecording();
                    timer = new Timer(Tick, null, 0, Math.Max(100, settings.RefreshMs));
                    Interlocked.Exchange(ref running, 1);
                    return LightingResult.Ok("WASAPI 系统输出回采已启动。");
                }
                catch (Exception ex)
                {
                    StopCapture();
                    return LightingResult.Fail("音频回采启动失败：" + ex.Message);
                }
            });
        }

        public async Task StopAsync()
        {
            Timer oldTimer = Interlocked.Exchange(ref timer, null);
            if (oldTimer != null)
                oldTimer.Dispose();
            Interlocked.Exchange(ref running, 0);
            await Task.Run((Action)StopCapture).ConfigureAwait(false);
            lock (frameSync)
            {
                latestFrame = null;
                consumedSequence = 0;
            }
            lowLevel = 0;
            highLevel = 0;
        }

        private void Capture_DataAvailable(object sender, WaveInEventArgs args)
        {
            try
            {
                WaveFormat format = capture.WaveFormat;
                if (format.BitsPerSample != 32 || args.BytesRecorded < 4)
                    return;
                WaveBuffer buffer = new WaveBuffer(args.Buffer);
                int count = args.BytesRecorded / 4;
                float[] samples = new float[count];
                Array.Copy(buffer.FloatBuffer, samples, count);
                AudioLevelFrame frame = analyzer.Analyze(samples, count, format.SampleRate, format.Channels,
                    Interlocked.Increment(ref sequence), DateTime.UtcNow, settings);
                lock (frameSync)
                    latestFrame = frame;
            }
            catch (Exception ex)
            {
                Logger.Info("[WARN] 音频帧分析失败：" + ex.Message);
            }
        }

        private void Capture_RecordingStopped(object sender, StoppedEventArgs args)
        {
            if (args.Exception != null)
                Logger.Info("[WARN] WASAPI 音频回采停止：" + args.Exception.Message);
        }

        private void Tick(object state)
        {
            if (!IsRunning || Interlocked.CompareExchange(ref frameInFlight, 1, 0) != 0)
                return;
            try
            {
                AudioLevelFrame frame;
                lock (frameSync)
                    frame = latestFrame;

                bool fresh = frame != null && frame.Sequence != consumedSequence &&
                    (DateTime.UtcNow - frame.TimestampUtc).TotalMilliseconds < Math.Max(1000, settings.RefreshMs * 3);
                double targetLow = fresh ? frame.Low : 0;
                double targetHigh = fresh ? frame.High : 0;
                if (frame != null)
                    consumedSequence = frame.Sequence;

                lowLevel = Smooth(lowLevel, targetLow);
                highLevel = Smooth(highLevel, targetHigh);
                int inner = (int)Math.Round(highLevel * 100); // Treble / 内环
                int outer = (int)Math.Round(lowLevel * 100);  // Bass / 外环
                Task<LightingResult> send = adapter.ApplyAudioLevelAsync(inner, outer, settings.Colors);
                send.ContinueWith(t =>
                {
                    if (t.IsFaulted && t.Exception != null)
                        Logger.Info("[WARN] 音频灯效帧写入失败：" + t.Exception.GetBaseException().Message);
                    Interlocked.Exchange(ref frameInFlight, 0);
                }, TaskContinuationOptions.ExecuteSynchronously);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref frameInFlight, 0);
                Logger.Info("[WARN] 音频灯效调度失败：" + ex.Message);
            }
        }

        private double Smooth(double current, double target)
        {
            if (target >= current)
                return target;
            double value = current * settings.SilenceFalloff + target * (1.0 - settings.SilenceFalloff);
            return value < 0.005 ? 0 : value;
        }

        private void StopCapture()
        {
            WasapiLoopbackCapture old = capture;
            capture = null;
            if (old == null)
                return;
            try
            {
                old.DataAvailable -= Capture_DataAvailable;
                old.RecordingStopped -= Capture_RecordingStopped;
                old.StopRecording();
            }
            catch (Exception ex)
            {
                Logger.Info("[WARN] 停止音频采集失败：" + ex.Message);
            }
            finally
            {
                old.Dispose();
            }
        }

        public void Dispose()
        {
            Timer oldTimer = Interlocked.Exchange(ref timer, null);
            if (oldTimer != null)
                oldTimer.Dispose();
            Interlocked.Exchange(ref running, 0);
            StopCapture();
        }
    }
}
