using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

namespace PocketDesk;

/// <summary>
/// Runs ffmpeg: Desktop Duplication capture (ddagrab) -> NVENC H.264, low-latency, as FLV on stdout.
/// FLV gives exact frame boundaries plus the decoder config record, which the browser's WebCodecs decoder wants.
///
/// Messages it produces (sent to the device as-is):
///   [0]=2 config: 16-byte header, then the AVCDecoderConfigurationRecord
///   [0]=1 frame : [1]=1 if keyframe, [4..7]=timestamp ms (LE), [8..15]=host clock ms (double LE), then AVCC NAL units
/// </summary>
sealed class Streamer
{
    public const int HeaderSize = 16;

    readonly AppConfig cfg;
    readonly object gate = new();
    Process? proc;
    int gen;
    long startedTick;

    public Rectangle Bounds { get; private set; } = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
    public event Action<byte[]>? OnConfig;
    public event Action<byte[], bool>? OnFrame;
    public event Action<bool>? OnEnded; // arg: ended quickly after start (probably a hard failure)

    public Streamer(AppConfig cfg) { this.cfg = cfg; }

    public bool Running { get { lock (gate) return proc != null; } }

    public static string ResolveFfmpeg(string configured)
    {
        if (File.Exists(configured)) return Path.GetFullPath(configured);
        var exe = configured.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? configured : configured + ".exe";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { var p = Path.Combine(dir.Trim('"'), exe); if (File.Exists(p)) return p; } catch { }
        }
        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(winget))
        {
            var hit = Directory.EnumerateFiles(winget, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (hit != null) return hit;
        }
        return configured;
    }

    public void Start(Displays.Output output)
    {
        lock (gate)
        {
            StopLocked();
            int idx = output.Index;
            Bounds = output.Bounds;

            int fps = Math.Clamp(cfg.Fps, 15, 120);
            int br = Math.Clamp(cfg.BitrateMbps, 2, 100);
            // A VBV of about two frames keeps every frame close to the same size: steady latency.
            string buf = Math.Max(br * 2.0 / fps, 0.3).ToString("0.###", CultureInfo.InvariantCulture);
            string args = string.Join(' ',
                "-hide_banner -loglevel error -nostdin",
                $"-f lavfi -i ddagrab=output_idx={idx}:framerate={fps}:draw_mouse={(cfg.DrawCursor ? 1 : 0)}",
                "-c:v h264_nvenc -preset p1 -tune ull -zerolatency 1 -delay 0 -rc cbr",
                $"-b:v {br}M -maxrate {br}M -bufsize {buf}M -g {fps * 5} -bf 0 -profile:v high",
                "-flush_packets 1 -flvflags no_duration_filesize -f flv pipe:1");

            var psi = new ProcessStartInfo(cfg.Ffmpeg, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            var p = new Process { StartInfo = psi };
            p.Start();
            Native.AddToKillOnCloseJob(p.Handle);
            try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppLog.Write("ffmpeg: " + e.Data); };
            p.BeginErrorReadLine();
            proc = p;
            int g = ++gen;
            startedTick = Environment.TickCount64;
            new Thread(() => ReadLoop(p, g)) { IsBackground = true, Name = "flv-reader", Priority = ThreadPriority.AboveNormal }.Start();
            AppLog.Write($"stream start #{g}: output {idx} {Bounds} {fps} fps {br} Mbps");
        }
    }

    public void Stop() { lock (gate) StopLocked(); }

    void StopLocked()
    {
        if (proc == null) return;
        gen++;
        try { if (!proc.HasExited) proc.Kill(); proc.WaitForExit(2000); } catch { }
        proc.Dispose();
        proc = null;
        AppLog.Write("stream stopped");
    }

    void ReadLoop(Process p, int g)
    {
        try
        {
            var s = p.StandardOutput.BaseStream;
            var head = new byte[13];
            s.ReadExactly(head);
            if (head[0] != 'F' || head[1] != 'L' || head[2] != 'V') throw new InvalidDataException("ffmpeg did not send FLV");
            int headerSize = (int)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(5));
            if (headerSize > 9) s.ReadExactly(new byte[headerSize - 9]);

            var th = new byte[11];
            var prev = new byte[4];
            while (true)
            {
                s.ReadExactly(th);
                int type = th[0] & 0x1F;
                int size = th[1] << 16 | th[2] << 8 | th[3];
                uint ts = (uint)(th[7] << 24 | th[4] << 16 | th[5] << 8 | th[6]);
                var data = new byte[size];
                s.ReadExactly(data);
                s.ReadExactly(prev);
                if (type != 9 || size < 5 || Volatile.Read(ref gen) != g) continue;
                HandleVideoTag(data, ts);
            }
        }
        catch (EndOfStreamException) { }
        catch (Exception ex) { if (Volatile.Read(ref gen) == g) AppLog.Write("stream reader: " + ex.Message); }

        if (Volatile.Read(ref gen) == g)
        {
            bool quick = Environment.TickCount64 - startedTick < 4000;
            AppLog.Write("ffmpeg stopped on its own" + (quick ? " (right after start)" : ""));
            lock (gate) { if (gen == g && proc != null) { try { proc.Dispose(); } catch { } proc = null; } }
            OnEnded?.Invoke(quick);
        }
    }

    void HandleVideoTag(byte[] d, uint ts)
    {
        int b0 = d[0];
        int frameType, payloadAt;
        bool config;
        if ((b0 & 0x80) != 0)
        {
            // Enhanced FLV: [frameType:3|packetType:4][fourcc:4] ...
            frameType = (b0 >> 4) & 7;
            int pkt = b0 & 0x0F;
            if (pkt == 0) { config = true; payloadAt = 5; }
            else if (pkt == 1) { config = false; payloadAt = 8; }
            else if (pkt == 3) { config = false; payloadAt = 5; }
            else return;
        }
        else
        {
            frameType = b0 >> 4;
            if ((b0 & 0x0F) != 7) return; // not AVC
            if (d[1] == 0) config = true;
            else if (d[1] == 1) config = false;
            else return;
            payloadAt = 5;
        }
        if (d.Length <= payloadAt) return;

        int n = d.Length - payloadAt;
        var msg = new byte[HeaderSize + n];
        msg[0] = (byte)(config ? 2 : 1);
        msg[1] = (byte)(frameType == 1 ? 1 : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(4), ts);
        BinaryPrimitives.WriteDoubleLittleEndian(msg.AsSpan(8), HostServer.NowMs);
        Buffer.BlockCopy(d, payloadAt, msg, HeaderSize, n);

        if (config) OnConfig?.Invoke(msg);
        else OnFrame?.Invoke(msg, frameType == 1);
    }
}
