using System.Buffers.Binary;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Talknado.Client.Models.Helpers.Audio;

/// <summary>
/// Captures an auxiliary capture device (for example a virtual cable fed by a soundboard)
/// on its own thread. The signal is deliberately kept out of the microphone processing chain:
/// it is mixed into the already denoised frame, so noise suppression / gating never touch it.
/// </summary>
internal sealed class ExternalAudioSource : IDisposable
{
    private const int SampleRate = 48000;
    private const int FrameSamples = 480;
    private const int CaptureBufferMilliseconds = 20;

    // Enough to absorb scheduling jitter without ever building noticeable delay.
    private const int MaxQueuedFrames = 4;

    private readonly object _sync = new();
    private readonly Queue<short[]> _frames = new();
    private readonly string _deviceName;
    private readonly Action<string>? _onError;

    private CancellationTokenSource? _cts;
    private Thread? _thread;

    public ExternalAudioSource(string deviceName, Action<string>? onError)
    {
        _deviceName = deviceName;
        _onError = onError;
    }

    public void Start()
    {
        if (_thread != null)
            return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _thread = new Thread(() => CaptureLoop(token))
        {
            IsBackground = true,
            Name = "External audio capture"
        };
        _thread.Start();
    }

    private void CaptureLoop(CancellationToken token)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice? device = null;
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            for (int i = 0; i < devices.Count; i++)
            {
                var candidate = devices[i];
                if (candidate.FriendlyName == _deviceName)
                {
                    device = candidate;
                    break;
                }
            }

            if (device == null)
                throw new InvalidOperationException("Audio device not found: " + _deviceName);

            using (device)
                CaptureDevice(device, token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _onError?.Invoke(ex.Message);
        }
    }

    private void CaptureDevice(MMDevice device, CancellationToken token)
    {
        using var dataReady = new AutoResetEvent(false);
        using var stopped = new ManualResetEvent(false);
        // Declared last so it is disposed first: RecordingStopped can still signal `stopped`.
        using var capture = new WasapiCapture(device, true, CaptureBufferMilliseconds);

        int sourceSampleRate = capture.WaveFormat.SampleRate;
        int sourceChannels = capture.WaveFormat.Channels;

        var buffer = new BufferedWaveProvider(capture.WaveFormat)
        {
            BufferDuration = TimeSpan.FromMilliseconds(500),
            DiscardOnBufferOverflow = true,
            ReadFully = false
        };

        ISampleProvider provider = buffer.ToSampleProvider();
        if (sourceChannels > 1)
            provider = provider.ToMono();
        if (sourceSampleRate != SampleRate)
            provider = new WdlResamplingSampleProvider(provider, SampleRate);

        var frame = new float[FrameSamples];
        int filled = 0;
        Exception? captureError = null;

        capture.DataAvailable += (_, e) =>
        {
            ProAudioThread.Enter();
            buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
            try { dataReady.Set(); } catch (ObjectDisposedException) { }
        };
        capture.RecordingStopped += (_, e) =>
        {
            captureError = e.Exception;
            try { stopped.Set(); } catch (ObjectDisposedException) { }
        };

        capture.StartRecording();
        var waitHandles = new WaitHandle[] { dataReady, stopped, token.WaitHandle };
        try
        {
            while (true)
            {
                int signaled = WaitHandle.WaitAny(waitHandles);
                if (signaled == 2)
                    break;
                if (signaled == 1)
                {
                    if (captureError != null)
                        throw captureError;
                    break;
                }

                int read;
                while (!token.IsCancellationRequested && (read = provider.Read(frame, filled, FrameSamples - filled)) > 0)
                {
                    filled += read;
                    if (filled < FrameSamples)
                        continue;
                    filled = 0;
                    Enqueue(frame);
                }
            }
        }
        finally
        {
            capture.StopRecording();
        }
    }

    private void Enqueue(float[] frame)
    {
        var pcm = new short[frame.Length];
        for (int i = 0; i < frame.Length; i++)
        {
            float value = float.IsNaN(frame[i]) ? 0f : frame[i];
            pcm[i] = (short)Math.Clamp((int)Math.Round(value * 32767f), short.MinValue, short.MaxValue);
        }

        lock (_sync)
        {
            // Drop the oldest frame if the consumer falls behind, so latency never accumulates.
            while (_frames.Count >= MaxQueuedFrames)
                _frames.Dequeue();
            _frames.Enqueue(pcm);
        }
    }

    /// <summary>
    /// Saturating add of one queued external frame into a 16-bit little-endian PCM frame
    /// (already denoised by the caller).
    /// </summary>
    public void MixInto(byte[] pcm)
    {
        short[]? aux = null;
        lock (_sync)
        {
            if (_frames.Count > 0)
                aux = _frames.Dequeue();
        }
        if (aux == null)
            return;

        int count = Math.Min(aux.Length, pcm.Length / 2);
        for (int i = 0; i < count; i++)
        {
            int mixed = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2)) + aux[i];
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)Math.Clamp(mixed, short.MinValue, short.MaxValue));
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _thread?.Join(1000); } catch { }
        _cts?.Dispose();
        _cts = null;
        _thread = null;
        lock (_sync)
            _frames.Clear();
    }
}
