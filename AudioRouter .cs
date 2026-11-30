using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
namespace SHIMMO.AudioControl.Audio;

/// <summary>
/// Explicit capture-to-render path. Select a capture endpoint (for example VB-CABLE Output)
/// and a render endpoint. Never captures system loopback automatically, avoiding feedback loops.
/// </summary>
public sealed class AudioRouter : IDisposable
{
    private enum Kind { Unsupported, Float32, Pcm16, Pcm24, Pcm32 }

    private static readonly Guid SubFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubPcm = new("00000001-0000-0010-8000-00aa00389b71");

    private const int PrimeMs = 120;      // запас буфера при старте
    private const int MaxBufferMs = 220;    // выше этого блок пропускается (дрейф часов)

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
    private bool _timerRaised;

    private readonly object _gate = new();
    private readonly AudioProcessor _processor;
    private WasapiCapture? _capture;
    private WasapiOut? _output;
    private BufferedWaveProvider? _buffer;
    private Kind _kind;
    private int _rate, _channels;
    private float[] _scratch = Array.Empty<float>();
    private byte[] _bytes = Array.Empty<byte>();

    public bool IsRunning { get; private set; }
    public event Action<string>? Status;
    /// <summary>Поток аварийно остановился (устройство отключено и т.п.). UI должен вызвать Stop().</summary>
    public event Action<string>? Failed;

    public AudioRouter(AudioProcessor processor) => _processor = processor;

    public static IReadOnlyList<MMDevice> CaptureDevices()
    {
        using var e = new MMDeviceEnumerator();
        return e.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
    }
    public static IReadOnlyList<MMDevice> RenderDevices()
    {
        using var e = new MMDeviceEnumerator();
        return e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
    }

    private static Kind DetectKind(WaveFormat wf)
    {
        Guid? sub = (wf as WaveFormatExtensible)?.SubFormat;
        if (wf.Encoding == WaveFormatEncoding.IeeeFloat || sub == SubFloat)
            return wf.BitsPerSample == 32 ? Kind.Float32 : Kind.Unsupported;
        if (wf.Encoding == WaveFormatEncoding.Pcm || sub == SubPcm)
            return wf.BitsPerSample switch { 16 => Kind.Pcm16, 24 => Kind.Pcm24, 32 => Kind.Pcm32, _ => Kind.Unsupported };
        return Kind.Unsupported;
    }

    private static string Normalize(string n) => n.Replace("Output", "").Replace("Input", "").Trim();

    public void Start(string captureId, string renderId)
    {
        lock (_gate)
        {
            StopCore();
            try { using var pr = System.Diagnostics.Process.GetCurrentProcess(); pr.PriorityClass = System.Diagnostics.ProcessPriorityClass.High; } catch { }
            if (!_timerRaised) { try { timeBeginPeriod(1); _timerRaised = true; } catch { } }
            try
            {
                using var en = new MMDeviceEnumerator();
                var input = en.GetDevice(captureId);
                var output = en.GetDevice(renderId);

                if (Normalize(input.FriendlyName) == Normalize(output.FriendlyName))
                    throw new InvalidOperationException("Захват и вывод — это одно и то же виртуальное устройство (петля). Выберите реальный выход.");

                _processor.Reset();
                _capture = new WasapiCapture(input, true, 100); // событийный режим: без опроса по таймеру Windows (он давал разрывы)
                var wf = _capture.WaveFormat;
                _kind = DetectKind(wf);
                if (_kind == Kind.Unsupported)
                    throw new NotSupportedException($"Формат устройства захвата не поддерживается ({wf.Encoding}, {wf.BitsPerSample} бит).");
                _rate = wf.SampleRate; _channels = wf.Channels;

                var floatFmt = WaveFormat.CreateIeeeFloatWaveFormat(_rate, _channels);
                _buffer = new BufferedWaveProvider(floatFmt) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromMilliseconds(600) };
                int primeBytes = _rate * _channels * 4 * PrimeMs / 1000;
                primeBytes -= primeBytes % (_channels * 4);
                _buffer.AddSamples(new byte[primeBytes], 0, primeBytes);

                var mix = output.AudioClient.MixFormat;
                ISampleProvider sp = _buffer.ToSampleProvider();
                if (_channels == 1 && mix.Channels == 2) sp = new MonoToStereoSampleProvider(sp);
                else if (_channels == 2 && mix.Channels == 1) sp = new StereoToMonoSampleProvider(sp);
                else if (_channels != mix.Channels)
                    throw new NotSupportedException($"Преобразование {_channels} -> {mix.Channels} каналов не поддерживается.");
                if (sp.WaveFormat.SampleRate != mix.SampleRate) sp = new WdlResamplingSampleProvider(sp, mix.SampleRate);

                _output = new WasapiOut(output, AudioClientShareMode.Shared, true, 100);
                _output.PlaybackStopped += OnPlaybackStopped;
                _output.Init(sp.ToWaveProvider());
                _output.Play();

                _capture.DataAvailable += OnData;
                _capture.RecordingStopped += OnCaptureStopped;
                _capture.StartRecording();
                IsRunning = true;
                Status?.Invoke("Обработка включена");
            }
            catch
            {
                StopCore();
                throw;
            }
        }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var buffer = _buffer;
        if (buffer == null || e.BytesRecorded <= 0) return;
        try
        {
            int bps = _kind switch { Kind.Pcm16 => 2, Kind.Pcm24 => 3, _ => 4 };
            int samples = e.BytesRecorded / bps;
            samples -= samples % _channels;
            if (samples <= 0) return;
            if (_scratch.Length < samples) _scratch = new float[samples];
            var src = e.Buffer;
            switch (_kind)
            {
                case Kind.Float32: Buffer.BlockCopy(src, 0, _scratch, 0, samples * 4); break;
                case Kind.Pcm16: for (int i = 0; i < samples; i++) _scratch[i] = BitConverter.ToInt16(src, i * 2) / 32768f; break;
                case Kind.Pcm24: for (int i = 0; i < samples; i++) { int o = i * 3; int v = (src[o] << 8) | (src[o + 1] << 16) | (src[o + 2] << 24); _scratch[i] = (v >> 8) / 8388608f; } break;
                case Kind.Pcm32: for (int i = 0; i < samples; i++) _scratch[i] = BitConverter.ToInt32(src, i * 4) / 2147483648f; break;
            }
            _processor.Process(_scratch, 0, samples, _rate, _channels);
            int n = samples * 4;
            if (_bytes.Length < n) _bytes = new byte[n];
            Buffer.BlockCopy(_scratch, 0, _bytes, 0, n);
            // дрейф часов: если накопилась лишняя задержка, пропускаем один блок (без щелчка от очистки)
            if (buffer.BufferedDuration > TimeSpan.FromMilliseconds(MaxBufferMs)) return;
            buffer.AddSamples(_bytes, 0, n);
        }
        catch (Exception ex)
        {
            Failed?.Invoke("Ошибка обработки звука: " + ex.Message);
        }
    }

    private void OnCaptureStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null && IsRunning) Failed?.Invoke("Ошибка захвата (устройство отключено?): " + e.Exception.Message);
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null && IsRunning) Failed?.Invoke("Ошибка вывода (устройство отключено?): " + e.Exception.Message);
    }

    private void StopCore()
    {
        IsRunning = false;
        if (_capture != null)
        {
            _capture.DataAvailable -= OnData;
            _capture.RecordingStopped -= OnCaptureStopped;
            try { _capture.StopRecording(); } catch { }
            try { _capture.Dispose(); } catch { }
            _capture = null;
        }
        if (_output != null)
        {
            _output.PlaybackStopped -= OnPlaybackStopped;
            try { _output.Stop(); } catch { }
            try { _output.Dispose(); } catch { }
            _output = null;
        }
        _buffer = null;
        if (_timerRaised) { try { timeEndPeriod(1); } catch { } _timerRaised = false; }
    }

    public void Stop()
    {
        lock (_gate)
        {
            bool was = IsRunning || _capture != null || _output != null;
            StopCore();
            if (was) Status?.Invoke("Обработка выключена");
        }
    }

    public void Dispose() => Stop();
}
