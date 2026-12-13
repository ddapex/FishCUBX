using System;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace CubixFishBot;

/// <summary>
/// Слушает звук только процесса Minecraft (WASAPI process loopback) и ловит
/// всплеск — звук поклёвки (random.splash, громкость 0.25, pitch 0.6..1.4).
/// Discord, Chrome и остальная система в анализ не попадают.
/// </summary>
public sealed class AudioWatcher : IDisposable
{
    const int BlockMs = 10;        // окно RMS
    const int HistoryMs = 2500;    // фон считаем как минимум за 2.5 с
    const int RingSeconds = 10;    // сколько звука держим для WAV-дампа

    // Порог срабатывания: тихий всплеск на фоне воды.
    public float MinLevel = 0.0012f;   // абсолютный минимум RMS
    public float Ratio = 1.7f;         // и во сколько раз выше фона
    public float Delta = 0.0015f;      // или на сколько абсолютно выше фона
    // Всплеск — короткий щелчок/всплеск, его пик заметно выше RMS.
    public float PeakMin = 0.012f;
    public float PeakRatio = 2.0f;
    public float PeakDelta = 0.008f;

    readonly object _sync = new object();
    ProcessLoopbackCapture _capture;
    WaveFormat _fmt;
    int _channels;
    int _bytesPerSample;
    bool _isFloat;
    volatile bool _running;

    float[] _block;
    int _blockFill;

    float[] _hist;
    int _histPos, _histCount;

    float[] _peakHist;
    int _peakHistPos, _peakHistCount;

    float[] _ring;
    int _ringPos, _ringCount;

    long _lastBiteTick;
    int _biteSeq;
    float _lastBiteLevel;
    float _lastBiteBaseline;
    float _lastBitePeak;
    float _lastLevel;
    float _lastBaseline;
    float _lastPeak;
    float _lastPeakBaseline;
    float _maxLevel;
    float _maxPeak;
    long _dataEvents;
    long _blocks;
    string _lastError = "";

    public bool Running => _running;
    public string LastError => _lastError;
    public int BiteSeq => Volatile.Read(ref _biteSeq);
    public float LastBiteLevel => _lastBiteLevel;
    public float LastBiteBaseline => _lastBiteBaseline;
    public float LastBitePeak => _lastBitePeak;
    public float LastLevel => _lastLevel;
    public float LastBaseline => _lastBaseline;
    public float LastPeak => _lastPeak;
    public float LastPeakBaseline => _lastPeakBaseline;
    public float MaxLevel => _maxLevel;
    public float MaxPeak => _maxPeak;
    public long DataEvents => Interlocked.Read(ref _dataEvents);
    public long Blocks => Interlocked.Read(ref _blocks);
    public double MsSinceBite => _lastBiteTick == 0 ? double.MaxValue : Environment.TickCount64 - _lastBiteTick;
    public string FormatDescription => _fmt == null ? "" : $"{_fmt.SampleRate} Гц, {_fmt.Channels} кан., {_fmt.BitsPerSample} бит";

    public bool Start(int processId)
    {
        if (_running) return true;
        DisposeCapture();
        try
        {
            var capture = new ProcessLoopbackCapture();
            _fmt = capture.WaveFormat;
            _channels = Math.Max(1, _fmt.Channels);
            _bytesPerSample = Math.Max(1, _fmt.BlockAlign / _channels);
            _isFloat = _fmt.BitsPerSample == 32;
            if (_fmt.BitsPerSample != 32 && _fmt.BitsPerSample != 16)
                throw new NotSupportedException($"формат {_fmt.BitsPerSample} бит не поддерживается");

            lock (_sync)
            {
                _block = new float[Math.Max(64, _fmt.SampleRate * BlockMs / 1000)];
                _blockFill = 0;
                _hist = new float[Math.Max(16, HistoryMs / BlockMs)];
                _histPos = _histCount = 0;
                _peakHist = new float[Math.Max(16, HistoryMs / BlockMs)];
                _peakHistPos = _peakHistCount = 0;
                _ring = new float[_fmt.SampleRate * RingSeconds];
                _ringPos = _ringCount = 0;
                _lastBiteTick = 0;
                _biteSeq = 0;
                _lastLevel = _lastBaseline = _lastPeak = _lastPeakBaseline = 0;
                _maxLevel = _maxPeak = 0;
                _dataEvents = 0;
                _blocks = 0;
            }

            capture.DataAvailable += OnDataAvailable;
            capture.Stopped += OnRecordingStopped;
            _capture = capture;
            _running = true;
            if (!capture.Start(processId))
            {
                _running = false;
                _lastError = capture.LastError;
                DisposeCapture();
                return false;
            }
            _lastError = "";
            return true;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            DisposeCapture();
            return false;
        }
    }

    void OnRecordingStopped(string error)
    {
        _running = false;
        if (!string.IsNullOrWhiteSpace(error)) _lastError = error;
    }

    void OnDataAvailable(byte[] buffer, int bytes)
    {
        if (!_running) return;
        Interlocked.Increment(ref _dataEvents);
        try
        {
            int blockAlign = _fmt.BlockAlign;
            int perSample = _bytesPerSample;
            var buf = buffer;
            for (int off = 0; off + blockAlign <= bytes; off += blockAlign)
            {
                float mono = 0f;
                for (int ch = 0; ch < _channels; ch++)
                {
                    int o = off + ch * perSample;
                    if (o + perSample > bytes) break;
                    mono += _isFloat ? BitConverter.ToSingle(buf, o) : BitConverter.ToInt16(buf, o) / 32768f;
                }
                mono /= _channels;
                _block[_blockFill++] = mono;
                if (_blockFill >= _block.Length) ProcessBlock();
            }
        }
        catch
        {
            // звук не должен ронять бота
        }
    }

    void ProcessBlock()
    {
        int n = _block.Length;
        double sum = 0;
        float peak = 0;
        for (int i = 0; i < n; i++)
        {
            float v = _block[i];
            sum += v * v;
            float a = Math.Abs(v);
            if (a > peak) peak = a;
        }
        _blockFill = 0;
        float rms = (float)Math.Sqrt(sum / n);

        lock (_sync)
        {
            if (_hist == null || _ring == null || _peakHist == null) return;
            Interlocked.Increment(ref _blocks);

            _hist[_histPos] = rms;
            _histPos = (_histPos + 1) % _hist.Length;
            if (_histCount < _hist.Length) _histCount++;

            _peakHist[_peakHistPos] = peak;
            _peakHistPos = (_peakHistPos + 1) % _peakHist.Length;
            if (_peakHistCount < _peakHist.Length) _peakHistCount++;

            float baseline = float.MaxValue;
            for (int i = 0; i < _histCount; i++)
                if (_hist[i] < baseline) baseline = _hist[i];
            float peakBaseline = float.MaxValue;
            for (int i = 0; i < _peakHistCount; i++)
                if (_peakHist[i] < peakBaseline) peakBaseline = _peakHist[i];

            _lastLevel = rms;
            _lastBaseline = baseline;
            _lastPeak = peak;
            _lastPeakBaseline = peakBaseline;
            if (rms > _maxLevel) _maxLevel = rms;
            if (peak > _maxPeak) _maxPeak = peak;

            for (int i = 0; i < n; i++)
            {
                _ring[_ringPos] = _block[i];
                _ringPos = (_ringPos + 1) % _ring.Length;
                if (_ringCount < _ring.Length) _ringCount++;
            }

            long now = Environment.TickCount64;
            bool cooldown = now - _lastBiteTick > 380;
            bool loud = rms >= MinLevel;
            bool jump = rms >= baseline * Ratio || rms >= baseline + Delta;
            bool peakLoud = peak >= PeakMin;
            bool peakJump = peak >= peakBaseline * PeakRatio || peak >= peakBaseline + PeakDelta;
            if (cooldown && ((loud && jump) || (peakLoud && peakJump)))
            {
                _lastBiteTick = now;
                _lastBiteLevel = rms;
                _lastBiteBaseline = baseline;
                _lastBitePeak = peak;
                Interlocked.Increment(ref _biteSeq);
            }
        }
    }

    /// <summary>Сохраняет последние секунды звука в WAV — для разбора поклёвок.</summary>
    public string DumpWav(string tag, bool async = true)
    {
        float[] data;
        int rate;
        lock (_sync)
        {
            if (_ring == null || _ringCount < 100) return null;
            data = new float[_ringCount];
            int start = (_ringPos - _ringCount + _ring.Length) % _ring.Length;
            for (int i = 0; i < _ringCount; i++) data[i] = _ring[(start + i) % _ring.Length];
            rate = _fmt.SampleRate;
        }
        if (async)
        {
            ThreadPool.QueueUserWorkItem(_ => { try { WriteWav(data, rate, tag); } catch { } });
            return null;
        }
        return WriteWav(data, rate, tag);
    }

    static string WriteWav(float[] data, int rate, string tag)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "debug", "audio");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, tag + "_" + DateTime.Now.ToString("HHmmss_fff") + ".wav");
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        int dataBytes = data.Length * 2;
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(rate);
        bw.Write(rate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        for (int i = 0; i < data.Length; i++)
        {
            int v = (int)(Math.Clamp(data[i], -1f, 1f) * 32767f);
            bw.Write((short)v);
        }
        return path;
    }

    void DisposeCapture()
    {
        _running = false;
        var cap = Interlocked.Exchange(ref _capture, null);
        if (cap == null) return;
        try { cap.DataAvailable -= OnDataAvailable; cap.Stopped -= OnRecordingStopped; } catch { }
        // Stop ждёт поток захвата, поэтому _sync здесь не держим:
        // иначе возможен дедлок с ProcessBlock.
        try { cap.Stop(); } catch { }
        try { cap.Dispose(); } catch { }
    }

    public void Dispose()
    {
        DisposeCapture();
        lock (_sync)
        {
            _hist = null;
            _peakHist = null;
            _ring = null;
            _block = null;
        }
    }
}
