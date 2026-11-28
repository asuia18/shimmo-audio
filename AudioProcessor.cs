namespace SHIMMO.AudioControl.Audio;

/// <summary>
/// Float PCM DSP chain: gate -> leveling (slow AGC) -> compressor -> 10-band EQ -> master -> limiter.
/// Все детекторы и гейны сглажены (attack/release), EQ и динамика работают отдельно по каждому каналу/в связке,
/// поэтому нет искажений от пересчёта усиления на каждом сэмпле.
/// </summary>
public sealed class AudioProcessor
{
    public const int Bands = 10;

    public float MasterGain { get; set; } = 1f;
    public float ThresholdDb { get; set; } = -18f;
    public float CompressionRatio { get; set; } = 3f;
    public float LimiterCeiling { get; set; } = .95f;
    public float TargetLevelDb { get; set; } = -18f;
    public bool LevelingEnabled { get; set; } = true;
    public bool CompressorEnabled { get; set; } = true;
    public bool LimiterEnabled { get; set; } = true;
    public bool GateEnabled { get; set; }
    public float GateThresholdDb { get; set; } = -55f;
    public float[] EqDb { get; } = new float[Bands];

    private static readonly float[] Centers = { 31.25f, 62.5f, 125f, 250f, 500f, 1000f, 2000f, 4000f, 8000f, 16000f };

    private int _rate, _channels;
    private Biquad[][] _filters = Array.Empty<Biquad[]>();
    private readonly float[] _appliedDb = new float[Bands];
    private readonly bool[] _eqActive = new bool[Bands];

    private float _gateEnv, _gateGain = 1f, _gateHold, _gateAtk, _gateRel;
    private bool _gateOpen = true;
    private float _rmsSq, _rmsCoef, _levelGain = 1f, _levelAtk, _levelRel;
    private float _compRed, _compAtk, _compRel;
    private float _limGain = 1f, _limRel;

    /// <summary>Сбросить состояние фильтров/детекторов (вызывать перед запуском потока).</summary>
    public void Reset() => _rate = 0;

    private static float Coef(float ms, int sr) => 1f - MathF.Exp(-1f / (ms * 0.001f * sr));

    private void Reconfigure(int sr, int ch)
    {
        _rate = sr; _channels = ch;
        _filters = new Biquad[ch][];
        for (int c = 0; c < ch; c++)
        {
            _filters[c] = new Biquad[Bands];
            for (int b = 0; b < Bands; b++) _filters[c][b] = new Biquad();
        }
        for (int b = 0; b < Bands; b++) { _appliedDb[b] = float.NaN; _eqActive[b] = false; }

        _gateEnv = 0; _gateGain = 1f; _gateOpen = true;
        _rmsSq = 0; _levelGain = 1f; _compRed = 0; _limGain = 1f;

        _gateHold = MathF.Exp(-1f / (0.030f * sr));
        _gateAtk = Coef(2, sr);
        _gateRel = Coef(40, sr);
        _rmsCoef = Coef(400, sr);
        _levelAtk = Coef(80, sr);
        _levelRel = Coef(1500, sr);
        _compAtk = Coef(5, sr);
        _compRel = Coef(150, sr);
        _limRel = Coef(100, sr);
    }

    private void UpdateEq()
    {
        for (int b = 0; b < Bands; b++)
        {
            float db = EqDb[b];
            if (db == _appliedDb[b]) continue;
            _appliedDb[b] = db;
            bool active = MathF.Abs(db) >= 0.05f && Centers[b] < _rate * 0.45f;
            if (active && !_eqActive[b])
                for (int c = 0; c < _channels; c++) _filters[c][b].Reset();
            _eqActive[b] = active;
            if (active)
                for (int c = 0; c < _channels; c++) _filters[c][b].ConfigurePeak(_rate, Centers[b], db, 1.0);
        }
    }

    /// <summary>Обрабатывает interleaved float-буфер на месте. count — число сэмплов (не фреймов).</summary>
    public void Process(float[] buf, int offset, int count, int sampleRate, int channels)
    {
        if (channels < 1 || sampleRate < 8000 || count <= 0) return;
        if (sampleRate != _rate || channels != _channels) Reconfigure(sampleRate, channels);
        UpdateEq();

        int frames = count / channels;
        bool gate = GateEnabled, lvl = LevelingEnabled, comp = CompressorEnabled, lim = LimiterEnabled;
        float gateOpenThr = DbToAmp(GateThresholdDb), gateCloseThr = DbToAmp(GateThresholdDb - 4f);
        float thrDb = ThresholdDb, ratio = MathF.Max(1f, CompressionRatio);
        float master = MasterGain, ceil = Math.Clamp(LimiterCeiling, .1f, 1f), targetDb = TargetLevelDb;
        if (!gate) { _gateGain = 1f; _gateOpen = true; }
        if (!comp) _compRed = 0f;

        for (int f = 0; f < frames; f++)
        {
            int i = offset + f * channels;
            float peak = 0f, sumSq = 0f;
            for (int c = 0; c < channels; c++)
            {
                float s = buf[i + c];
                if (!float.IsFinite(s)) { s = 0f; buf[i + c] = 0f; }
                float a = MathF.Abs(s);
                if (a > peak) peak = a;
                sumSq += s * s;
            }

            float gain = 1f;

            if (gate)
            {
                _gateEnv = peak > _gateEnv ? peak : _gateEnv * _gateHold;
                if (_gateOpen) { if (_gateEnv < gateCloseThr) _gateOpen = false; }
                else if (_gateEnv > gateOpenThr) _gateOpen = true;
                float tgt = _gateOpen ? 1f : 0f;
                _gateGain += (tgt - _gateGain) * (tgt > _gateGain ? _gateAtk : _gateRel);
                gain *= _gateGain;
            }

            if (lvl)
            {
                float p = sumSq / channels * gain * gain;
                _rmsSq += (p - _rmsSq) * _rmsCoef;
                if (_rmsSq > 1e-6f) // выше -60 dBFS RMS; на тишине усиление замораживается
                {
                    float levelDb = 10f * MathF.Log10(_rmsSq);
                    float desired = DbToAmp(Math.Clamp(targetDb - levelDb, -12f, 12f));
                    _levelGain += (desired - _levelGain) * (desired < _levelGain ? _levelAtk : _levelRel);
                }
                gain *= _levelGain;
            }

            if (comp)
            {
                float db = 20f * MathF.Log10(MathF.Max(peak * gain, 1e-6f));
                float over = db - thrDb;
                float tgt = over > 0f ? over * (1f - 1f / ratio) : 0f;
                _compRed += (tgt - _compRed) * (tgt > _compRed ? _compAtk : _compRel);
                gain *= DbToAmp(-_compRed);
            }

            float outPeak = 0f;
            for (int c = 0; c < channels; c++)
            {
                float x = buf[i + c] * gain;
                var fl = _filters[c];
                for (int b = 0; b < Bands; b++)
                    if (_eqActive[b]) x = fl[b].Process(x);
                x *= master;
                buf[i + c] = x;
                float a = MathF.Abs(x);
                if (a > outPeak) outPeak = a;
            }

            if (lim)
            {
                float need = outPeak > ceil ? ceil / outPeak : 1f;
                _limGain = need < _limGain ? need : MathF.Min(need, _limGain + (1f - _limGain) * _limRel);
                for (int c = 0; c < channels; c++)
                    buf[i + c] = Math.Clamp(buf[i + c] * _limGain, -ceil, ceil);
            }
            else
            {
                for (int c = 0; c < channels; c++)
                    buf[i + c] = Math.Clamp(buf[i + c], -1f, 1f);
            }
        }
    }

    private static float DbToAmp(float db) => MathF.Pow(10f, db / 20f);

    private sealed class Biquad
    {
        double b0 = 1, b1, b2, a1, a2, z1, z2;
        public void Reset() { z1 = 0; z2 = 0; }
        public void ConfigurePeak(double sr, double f, double gain, double q)
        {
            double A = Math.Pow(10, gain / 40), w = 2 * Math.PI * f / sr, alpha = Math.Sin(w) / (2 * q), c = Math.Cos(w);
            double a0 = 1 + alpha / A;
            b0 = (1 + alpha * A) / a0; b1 = (-2 * c) / a0; b2 = (1 - alpha * A) / a0;
            a1 = (-2 * c) / a0; a2 = (1 - alpha / A) / a0;
        }
        public float Process(float x)
        {
            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            return (float)y;
        }
    }
}
