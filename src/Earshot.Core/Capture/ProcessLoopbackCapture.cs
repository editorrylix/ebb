using System.Runtime.InteropServices;
using Earshot.Core.Capture.Interop;

namespace Earshot.Core.Capture;

/// <summary>Receives blocks of interleaved 32-bit float samples.</summary>
public delegate void AudioBlockHandler(ReadOnlySpan<float> interleaved, int channels, int sampleRate);

/// <summary>
/// Captures the audio rendered by one process (and its child processes) using
/// WASAPI process loopback. The game's own output is untouched: this is a passive tap,
/// and it does not read or touch the game process's memory.
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;

    private const long BufferDurationHns = 200 * 10_000; // 200 ms

    private readonly IAudioClient _audioClient;
    private readonly IAudioCaptureClient _captureClient;
    private readonly AutoResetEvent _samplesReady = new(false);
    private readonly Thread _thread;
    private volatile bool _stopping;
    private bool _disposed;

    public int ProcessId { get; }

    /// <summary>Raised on the capture thread for every packet. Keep handlers fast.</summary>
    public event AudioBlockHandler? DataAvailable;

    /// <summary>Raised (on the capture thread) if capture stops unexpectedly.</summary>
    public event EventHandler<Exception>? Faulted;

    /// <summary>
    /// Process loopback capture. Documented from build 20348, but it works from Windows 10 2004 (19041),
    /// as OBS relies on; if activation fails on some build, the engine retries and simply never ducks.
    /// </summary>
    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

    private ProcessLoopbackCapture(int processId, IAudioClient audioClient, IAudioCaptureClient captureClient)
    {
        ProcessId = processId;
        _audioClient = audioClient;
        _captureClient = captureClient;
        _thread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = $"Ebb capture (pid {processId})",
            Priority = ThreadPriority.AboveNormal,
        };
    }

    /// <summary>Activates a loopback client for <paramref name="processId"/> and starts capturing.</summary>
    /// <param name="includeProcessTree">
    /// true: capture only this process tree (the game).
    /// false: capture everything except this process tree.
    /// </param>
    public static async Task<ProcessLoopbackCapture> StartAsync(int processId, bool includeProcessTree = true,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException(
                "Capturing a single app's audio needs Windows 10 version 2004 or later, or Windows 11.");

        var audioClient = await ActivateAsync(processId, includeProcessTree, cancellationToken).ConfigureAwait(false);

        var format = WaveFormatEx.IeeeFloat(SampleRate, Channels);
        const uint flags = CoreAudioConstants.AUDCLNT_STREAMFLAGS_LOOPBACK
                           | CoreAudioConstants.AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                           | CoreAudioConstants.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                           | CoreAudioConstants.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

        Check(audioClient.Initialize(AudioClientShareMode.Shared, flags, BufferDurationHns, 0, ref format, IntPtr.Zero),
            "IAudioClient.Initialize");

        var iid = CoreAudioConstants.IID_IAudioCaptureClient;
        Check(audioClient.GetService(ref iid, out var serviceObj), "IAudioClient.GetService");
        var captureClient = (IAudioCaptureClient)serviceObj;

        var capture = new ProcessLoopbackCapture(processId, audioClient, captureClient);
        Check(audioClient.SetEventHandle(capture._samplesReady.SafeWaitHandle.DangerousGetHandle()),
            "IAudioClient.SetEventHandle");
        Check(audioClient.Start(), "IAudioClient.Start");
        capture._thread.Start();
        return capture;
    }

    private static async Task<IAudioClient> ActivateAsync(int processId, bool includeTree, CancellationToken ct)
    {
        var activationParams = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationType.ProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = (uint)processId,
                ProcessLoopbackMode = includeTree
                    ? ProcessLoopbackMode.IncludeTargetProcessTree
                    : ProcessLoopbackMode.ExcludeTargetProcessTree,
            },
        };

        int paramsSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(paramsSize);
        IntPtr propVariantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        try
        {
            Marshal.StructureToPtr(activationParams, paramsPtr, false);
            Marshal.StructureToPtr(new PropVariantBlob
            {
                vt = CoreAudioConstants.VT_BLOB,
                cbSize = (uint)paramsSize,
                pBlobData = paramsPtr,
            }, propVariantPtr, false);

            var handler = new ActivationCompletionHandler();
            var iid = CoreAudioConstants.IID_IAudioClient;
            Check(NativeMethods.ActivateAudioInterfaceAsync(CoreAudioConstants.VirtualAudioDeviceProcessLoopback,
                ref iid, propVariantPtr, handler, out var operation), "ActivateAudioInterfaceAsync");

            using (ct.Register(() => handler.Completion.TrySetCanceled(ct)))
            {
                var client = await handler.Completion.Task.ConfigureAwait(false);
                GC.KeepAlive(operation);
                return client;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(propVariantPtr);
            Marshal.FreeHGlobal(paramsPtr);
        }
    }

    private void CaptureLoop()
    {
        uint taskIndex = 0;
        IntPtr avrt = IntPtr.Zero;
        try { avrt = NativeMethods.AvSetMmThreadCharacteristics("Audio", ref taskIndex); }
        catch (DllNotFoundException) { }

        float[] scratch = new float[SampleRate * Channels / 2];
        try
        {
            while (!_stopping)
            {
                // Process loopback delivers no packets while the game is silent, so wake up
                // periodically to remain responsive to Stop().
                _samplesReady.WaitOne(100);
                if (_stopping) break;

                while (true)
                {
                    Check(_captureClient.GetNextPacketSize(out uint packetFrames), "GetNextPacketSize");
                    if (packetFrames == 0) break;

                    Check(_captureClient.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _),
                        "GetBuffer");
                    int samples = (int)frames * Channels;
                    if (scratch.Length < samples) scratch = new float[samples];

                    if ((flags & CoreAudioConstants.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || data == IntPtr.Zero)
                        Array.Clear(scratch, 0, samples);
                    else
                        Marshal.Copy(data, scratch, 0, samples);

                    Check(_captureClient.ReleaseBuffer(frames), "ReleaseBuffer");
                    DataAvailable?.Invoke(new ReadOnlySpan<float>(scratch, 0, samples), Channels, SampleRate);
                }
            }
        }
        catch (Exception ex) when (!_stopping)
        {
            Faulted?.Invoke(this, ex);
        }
        catch
        {
            // Errors while stopping are expected (e.g. the process exited).
        }
        finally
        {
            if (avrt != IntPtr.Zero) NativeMethods.AvRevertMmThreadCharacteristics(avrt);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopping = true;
        _samplesReady.Set();
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(1000);
        try { _audioClient.Stop(); } catch { /* process may already be gone */ }
        Marshal.ReleaseComObject(_captureClient);
        Marshal.ReleaseComObject(_audioClient);
        _samplesReady.Dispose();
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} failed (0x{hr:X8}).", hr);
    }

    [ComVisible(true)]
    private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public TaskCompletionSource<IAudioClient> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out int hr, out object activated);
                if (hr < 0)
                    Completion.TrySetException(new COMException($"Audio activation failed (0x{hr:X8}).", hr));
                else
                    Completion.TrySetResult((IAudioClient)activated);
            }
            catch (Exception ex)
            {
                Completion.TrySetException(ex);
            }
        }
    }
}
