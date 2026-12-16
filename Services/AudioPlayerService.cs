using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundTouch;

namespace OsuMusicPlayer.Services;

public sealed class SoundTouchSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly SoundTouchProcessor _processor;
    private readonly object _sync = new();
    private float[] _sourceBuffer;
    private double _speed = 1.0;
    private bool _preservePitch = true;
    private bool _endReached;

    public WaveFormat WaveFormat => _source.WaveFormat;

    public SoundTouchSampleProvider(ISampleProvider source)
    {
        _source = source;
        _processor = new SoundTouchProcessor
        {
            SampleRate = source.WaveFormat.SampleRate,
            Channels = source.WaveFormat.Channels
        };
        _sourceBuffer = new float[source.WaveFormat.SampleRate * source.WaveFormat.Channels / 10];
    }

    public void SetSpeedAndPitch(double speed, bool preservePitch)
    {
        lock (_sync)
        {
            _speed = Math.Clamp(speed, 0.5, 2.0);
            _preservePitch = preservePitch;
            if (_preservePitch)
            {
                _processor.Rate = 1.0;
                _processor.Tempo = _speed;
            }
            else
            {
                _processor.Tempo = 1.0;
                _processor.Rate = _speed;
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _processor.Clear();
            _endReached = false;
        }
    }

    public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public int Read(Span<float> buffer)
    {
        lock (_sync)
        {
            // Zero-overhead passthrough at normal 1.0x speed
            if (Math.Abs(_speed - 1.0) < 0.005)
            {
                return _source.Read(buffer);
            }

            int channels = WaveFormat.Channels;
            int count = buffer.Length;
            int samplesWritten = 0;

            while (samplesWritten < count)
            {
                if (_processor.AvailableSamples == 0)
                {
                    if (_endReached) break;
                    int read = _source.Read(_sourceBuffer.AsSpan());
                    if (read == 0)
                    {
                        _endReached = true;
                        _processor.Flush();
                    }
                    else
                    {
                        _processor.PutSamples(_sourceBuffer, read / channels);
                    }
                }

                int framesNeeded = (count - samplesWritten) / channels;
                if (framesNeeded <= 0) break;

                var span = buffer.Slice(samplesWritten, framesNeeded * channels);
                int framesReceived = _processor.ReceiveSamples(span, framesNeeded);
                if (framesReceived == 0)
                {
                    if (_endReached) break;
                }
                else
                {
                    samplesWritten += framesReceived * channels;
                }
            }

            return samplesWritten;
        }
    }
}

public sealed class AudioPlayerService : IDisposable
{
    private readonly object _lock = new();
    private IWavePlayer? _output;
    private WaveStream? _reader;
    private SoundTouchSampleProvider? _stProvider;
    private VolumeSampleProvider? _volProvider;
    private int _playGeneration;

    private float _volume = 0.7f;
    private bool _muted;
    private double _speed = 1.0;
    private bool _preservePitch = true;

    public event Action? TrackEnded;
    public event Action<string>? PlaybackError;

    public bool IsPlaying
    {
        get
        {
            lock (_lock) return _output?.PlaybackState == PlaybackState.Playing;
        }
    }

    public bool HasTrack
    {
        get
        {
            lock (_lock) return _reader != null;
        }
    }

    public TimeSpan CurrentTime
    {
        get
        {
            lock (_lock)
            {
                try { return _reader?.CurrentTime ?? TimeSpan.Zero; }
                catch { return TimeSpan.Zero; }
            }
        }
    }

    public TimeSpan TotalTime
    {
        get
        {
            lock (_lock)
            {
                try { return _reader?.TotalTime ?? TimeSpan.Zero; }
                catch { return TimeSpan.Zero; }
            }
        }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            ApplyVolume();
        }
    }

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            ApplyVolume();
        }
    }

    public double Speed => _speed;
    public bool PreservePitch => _preservePitch;

    public void SetSpeedAndPitch(double speed, bool preservePitch)
    {
        _speed = Math.Clamp(speed, 0.5, 2.0);
        _preservePitch = preservePitch;
        lock (_lock)
        {
            _stProvider?.SetSpeedAndPitch(_speed, _preservePitch);
        }
    }

    private void ApplyVolume()
    {
        lock (_lock)
        {
            if (_volProvider != null)
                _volProvider.Volume = _muted ? 0f : _volume;
        }
    }

    public bool LoadAndPlay(string filePath) => LoadInternal(filePath, autoPlay: true, startPosition: TimeSpan.Zero);

    public bool LoadPaused(string filePath, TimeSpan startPosition) => LoadInternal(filePath, autoPlay: false, startPosition: startPosition);

    private bool LoadInternal(string filePath, bool autoPlay, TimeSpan startPosition)
    {
        lock (_lock)
        {
            _playGeneration++;
            int gen = _playGeneration;
            DisposeCurrentUnsafe();

            if (!File.Exists(filePath))
            {
                if (autoPlay) PlaybackError?.Invoke("Файл не найден");
                return false;
            }

            try
            {
                string ext = Path.GetExtension(filePath);
                WaveStream reader;
                ISampleProvider sampleProvider;

                if (ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase))
                {
                    var vorbis = new VorbisWaveReader(filePath);
                    reader = vorbis;
                    sampleProvider = vorbis;
                }
                else
                {
                    var afr = new AudioFileReader(filePath);
                    reader = afr;
                    sampleProvider = afr;
                }

                if (startPosition > TimeSpan.Zero && reader.TotalTime.TotalSeconds > 1)
                {
                    double clampedSec = Math.Clamp(startPosition.TotalSeconds, 0, Math.Max(0, reader.TotalTime.TotalSeconds - 0.5));
                    reader.CurrentTime = TimeSpan.FromSeconds(clampedSec);
                }

                var st = new SoundTouchSampleProvider(sampleProvider);
                st.SetSpeedAndPitch(_speed, _preservePitch);

                var vol = new VolumeSampleProvider(st)
                {
                    Volume = _muted ? 0f : _volume
                };

                IWavePlayer output = CreateOutputDevice();
                output.Init(vol);
                output.PlaybackStopped += (_, e) =>
                {
                    bool naturalEnd = false;
                    lock (_lock)
                    {
                        if (gen == _playGeneration && e.Exception == null)
                            naturalEnd = true;
                    }
                    if (naturalEnd) TrackEnded?.Invoke();
                };

                _reader = reader;
                _stProvider = st;
                _volProvider = vol;
                _output = output;
                if (autoPlay) _output.Play();
                return true;
            }
            catch (Exception ex)
            {
                DisposeCurrentUnsafe();
                if (autoPlay) PlaybackError?.Invoke(ex.Message);
                return false;
            }
        }
    }

    private static IWavePlayer CreateOutputDevice()
    {
        return new WaveOut();
    }

    public void Play()
    {
        lock (_lock) _output?.Play();
    }

    public void Pause()
    {
        lock (_lock) _output?.Pause();
    }

    public void Seek(TimeSpan position)
    {
        lock (_lock)
        {
            if (_reader == null) return;
            try
            {
                var clamped = TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds, 0, Math.Max(0, _reader.TotalTime.TotalSeconds - 0.1)));
                _reader.CurrentTime = clamped;
                _stProvider?.Clear();
            }
            catch { }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _playGeneration++;
            DisposeCurrentUnsafe();
        }
    }

    private void DisposeCurrentUnsafe()
    {
        try { _output?.Stop(); } catch { }
        try { _output?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        _output = null;
        _reader = null;
        _stProvider = null;
        _volProvider = null;
    }

    public void Dispose()
    {
        Stop();
    }
}
