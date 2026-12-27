using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

static class Program
{
    [STAThread] static void Main()
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        new Application().Run(new Studio());
    }
}

// Ses kanalı: WASAPI -> WAV (ham ses her zaman saklanır)
class Track : IDisposable
{
    readonly IWaveIn cap; readonly WaveFileWriter w; readonly object gate = new();
    readonly Stopwatch clock; DateTime flushed = DateTime.UtcNow;
    public double Start = -1; public float Peak; public DateTime Last = DateTime.UtcNow; public string? Error;
    public Track(IWaveIn c, string file, Stopwatch s)
    {
        cap = c; clock = s; w = new WaveFileWriter(file, c.WaveFormat);
        c.DataAvailable += (_, e) =>
        {
            lock (gate)
            {
                if (!w.CanWrite) return;
                if (Start < 0) Start = clock.Elapsed.TotalSeconds - (double)e.BytesRecorded / c.WaveFormat.AverageBytesPerSecond;
                try
                {
                    w.Write(e.Buffer, 0, e.BytesRecorded);
                    if ((DateTime.UtcNow - flushed).TotalSeconds > 3) { w.Flush(); flushed = DateTime.UtcNow; }
                }
                catch (Exception x) { Error = x.Message; }
                float p = 0;
                if (c.WaveFormat.BitsPerSample == 32)
                    for (int i = 0; i + 3 < e.BytesRecorded; i += 4) p = Math.Max(p, Math.Abs(BitConverter.ToSingle(e.Buffer, i)));
                Peak = p; Last = DateTime.UtcNow;
            }
        };
        c.RecordingStopped += (_, e) => Error = e.Exception?.Message ?? Error;
        c.StartRecording();
    }
    public void Dispose()
    {
        try { cap.StopRecording(); } catch { }
        cap.Dispose(); lock (gate) w.Dispose();
    }
}

class Studio : Window
{
    readonly string app = AppContext.BaseDirectory;
    readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ProStudio");
    readonly StackPanel ui = new() { Margin = new Thickness(24) };
    readonly ComboBox mic, spk, res, fps, rate, preset, format, codec;
    readonly Slider micVol, sysVol;
    readonly ProgressBar micBar = Bar(), sysBar = Bar();
    readonly TextBlock status = Text("Hazır  •  F9: başlat / durdur"), info = Text("");
    readonly Button button = new() { Content = "● KAYDI BAŞLAT", Height = 48, FontSize = 18, Margin = new Thickness(0, 14, 0, 8), Background = Brushes.Crimson, Foreground = Brushes.White };
    readonly List<MMDevice> mics, spks;
    Process? video; Track? micTrack, sysTrack; WasapiOut? silence;
    Stopwatch clock = new(); double videoStart; string dir = "", stats = ""; bool busy;

    static TextBlock Text(string s) => new() { Text = s, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 2) };
    static ProgressBar Bar() => new() { Height = 8, Maximum = 1, Foreground = Brushes.LimeGreen };
    ComboBox Combo(string label, IEnumerable<string> items, int index = 0)
    {
        var c = new ComboBox { ItemsSource = items.ToList(), SelectedIndex = index, Foreground = Brushes.Black };
        ui.Children.Add(Text(label)); ui.Children.Add(c); return c;
    }
    Slider Volume(string label)
    {
        var s = new Slider { Maximum = 2, Value = 1 };
        ui.Children.Add(Text(label)); ui.Children.Add(s); return s;
    }

    public Studio()
    {
        Title = "Pro Recording Studio"; Width = 520; Height = 860;
        Background = new SolidColorBrush(Color.FromRgb(20, 21, 25));
        Content = new ScrollViewer { Content = ui, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var en = new MMDeviceEnumerator();
        mics = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        spks = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        int Def(List<MMDevice> l, DataFlow f, Role r)
        {
            try { var id = en.GetDefaultAudioEndpoint(f, r).ID; return Math.Max(0, l.FindIndex(d => d.ID == id)); } catch { return 0; }
        }
        mic = Combo("Mikrofon", mics.Select(d => d.FriendlyName).Append("Yok (sesin kaydedilmez)"), Def(mics, DataFlow.Capture, Role.Communications));
        ui.Children.Add(micBar); micVol = Volume("Ses seviyen");
        spk = Combo("Sistem / oyun sesi", spks.Select(d => d.FriendlyName).Append("Yok"), Def(spks, DataFlow.Render, Role.Multimedia));
        ui.Children.Add(sysBar); sysVol = Volume("Oyun sesi seviyesi");
        preset = Combo("Ses ayarı", new[] { "YouTuber Sesi", "Oyun Anlatımı (güçlü temizleme)", "Doğal Ses", "Ham Ses" });
        res = Combo("Çözünürlük", new[] { "Ekranın kendi çözünürlüğü", "1280x720", "1920x1080", "2560x1440", "3840x2160" }, 2);
        fps = Combo("FPS", new[] { "30", "60", "120" }, 1);
        rate = Combo("Video bit hızı (Mbps)", new[] { "8", "16", "24", "40" }, 1);
        codec = Combo("Codec", new[] { "H.264", "H.265" });
        format = Combo("Dosya türü", new[] { "mp4", "mkv" });
        ui.Children.Add(button); ui.Children.Add(status); ui.Children.Add(info);
        var open = new Button { Content = "Kayıt klasörünü aç", Height = 32 };
        ui.Children.Add(open);
        open.Click += (_, _) => { Directory.CreateDirectory(root); Process.Start("explorer.exe", $"\"{root}\""); };
        button.Click += async (_, _) => await Toggle();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += async (_, _) => await Tick(); timer.Start();
        Closing += (_, e) =>
        {
            if (video != null || busy) { e.Cancel = true; MessageBox.Show("Önce kaydı durdur ve işlemin bitmesini bekle."); }
        };
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(h).AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool done) =>
            {
                if (msg == 0x0312) { done = true; _ = Toggle(); }
                return IntPtr.Zero;
            });
            if (!RegisterHotKey(h, 1, 0x4000, 0x78)) status.Text = "F9 başka bir programda kullanılıyor.";
        };
    }
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint key);

    Process Ffmpeg(string args)
    {
        var p = new Process { StartInfo = new ProcessStartInfo(Path.Combine(app, "ffmpeg.exe"), "-hide_banner -y " + args)
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = app, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        p.Start(); return p;
    }
    async Task<(bool ok, string log)> Run(string args)
    {
        using var p = Ffmpeg(args);
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync(); await o;
        return (p.ExitCode == 0, await e);
    }
    async Task<string> Encoder(bool hevc)
    {
        var c = hevc ? "hevc" : "h264";
        foreach (var n in new[] { c + "_amf", c + "_nvenc", c + "_qsv" })
            if ((await Run($"-f lavfi -i color=s=1280x720:d=0.2 -pix_fmt nv12 -c:v {n} -f null -")).ok) return n;
        return hevc ? "libx265" : "libx264";
    }

    async Task Toggle()
    {
        if (busy) return;
        busy = true; button.IsEnabled = false;
        try { if (video == null) await Start(); else await Stop(); }
        catch (Exception x) { Cleanup(); status.Text = "Hata: " + x.Message; }
        busy = false; button.IsEnabled = true;
        button.Content = video == null ? "● KAYDI BAŞLAT" : "■ KAYDI DURDUR";
    }

    async Task Start()
    {
        status.Text = "Hazırlanıyor...";
        var enc = await Encoder(codec.SelectedIndex == 1);
        dir = Path.Combine(root, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
        Directory.CreateDirectory(dir);
        if (new DriveInfo(Path.GetPathRoot(dir)!).AvailableFreeSpace < 5L << 30) throw new Exception("Diskte en az 5 GB boş yer gerekli.");
        clock = Stopwatch.StartNew();
        if (mic.SelectedIndex < mics.Count) micTrack = new Track(new WasapiCapture(mics[mic.SelectedIndex]), Path.Combine(dir, "mikrofon_ham.wav"), clock);
        if (spk.SelectedIndex < spks.Count)
        {
            var d = spks[spk.SelectedIndex];
            // Sessizlik çalınmazsa loopback boşluk bırakır ve ses kayar
            silence = new WasapiOut(d, AudioClientShareMode.Shared, true, 100);
            silence.Init(new SilenceProvider(d.AudioClient.MixFormat)); silence.Play();
            sysTrack = new Track(new WasapiLoopbackCapture(d), Path.Combine(dir, "sistem.wav"), clock);
        }
        string f = fps.Text, src = "ddagrab=framerate=" + f;
        bool direct = res.SelectedIndex == 0 && (enc.EndsWith("amf") || enc.EndsWith("nvenc"));
        if (!direct)
        {
            src += ",hwdownload,format=bgra";
            if (res.SelectedIndex > 0)
            {
                var s = res.Text.Replace('x', ':');
                src += $",scale={s}:force_original_aspect_ratio=decrease:flags=bicubic,pad={s}:(ow-iw)/2:(oh-ih)/2";
            }
            src += ",scale=out_color_matrix=bt709,format=" + (enc.StartsWith("lib") ? "yuv420p" : "nv12");
        }
        int m = int.Parse(rate.Text);
        var fast = enc.StartsWith("lib") ? "-preset veryfast " : "";
        video = Ffmpeg($"-loglevel error -nostats -stats_period 0.2 -progress pipe:1 -f lavfi -i \"{src}\" -c:v {enc} {fast}-b:v {m}M -maxrate {m * 3 / 2}M -bufsize {m * 2}M -g {int.Parse(f) * 2} \"{Path.Combine(dir, "video.mkv")}\"");
        videoStart = double.MaxValue; var sw = clock; string frames = "0", drop = "0";
        video.OutputDataReceived += (_, e) =>
        {
            var kv = e.Data?.Split('=');
            if (kv == null || kv.Length < 2) return;
            if (kv[0] == "fps") frames = kv[1];
            if (kv[0] == "drop_frames") drop = kv[1];
            if (kv[0] == "out_time_us" && long.TryParse(kv[1], out var us) && us > 0)
                videoStart = Math.Min(videoStart, sw.Elapsed.TotalSeconds - us / 1e6);
            stats = $"{enc}  •  {frames} FPS  •  düşen kare: {drop}";
        };
        var log = Path.Combine(dir, "ffmpeg.log");
        video.ErrorDataReceived += (_, e) => { if (e.Data != null) try { File.AppendAllText(log, e.Data + "\n"); } catch { } };
        video.BeginOutputReadLine(); video.BeginErrorReadLine();
        try { video.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
    }

    void Cleanup()
    {
        if (video != null) { try { if (!video.HasExited) video.Kill(); } catch { } video.Dispose(); video = null; }
        micTrack?.Dispose(); sysTrack?.Dispose(); silence?.Dispose();
        micTrack = sysTrack = null; silence = null; micBar.Value = sysBar.Value = 0;
    }

    // Kapı (gate) yok: sessiz heceler ve kelime sonları kesilmez
    string Voice() => preset.SelectedIndex switch
    {
        0 => "highpass=f=75,bandreject=f=50:t=q:w=8,arnndn=m=rnn.rnnn:mix=0.7,deesser=i=0.3,equalizer=f=3000:t=q:w=1:g=2,acompressor=threshold=0.1:ratio=3:attack=10:release=250,loudnorm=I=-16:TP=-1.5:LRA=11",
        1 => "highpass=f=90,bandreject=f=50:t=q:w=8,arnndn=m=rnn.rnnn:mix=0.85,deesser=i=0.4,acompressor=threshold=0.08:ratio=4:attack=8:release=200,loudnorm=I=-15:TP=-1.5:LRA=9",
        2 => "highpass=f=60,arnndn=m=rnn.rnnn:mix=0.4,loudnorm=I=-16:TP=-1.5:LRA=14",
        _ => "anull"
    };

    async Task Stop()
    {
        status.Text = "Kaydediliyor ve ses işleniyor, programı kapatma...";
        var v = video!;
        if (!v.HasExited)
        {
            v.StandardInput.Write("q"); v.StandardInput.Flush();
            await Task.WhenAny(v.WaitForExitAsync(), Task.Delay(15000));
        }
        var tracks = new[] { (t: micTrack, file: "mikrofon_ham.wav", fx: $"aresample=48000,{Voice()},volume={micVol.Value:F2}"), (t: sysTrack, file: "sistem.wav", fx: $"aresample=48000,volume={sysVol.Value:F2}") };
        Cleanup();
        var inputs = $"-i \"{Path.Combine(dir, "video.mkv")}\"";
        var graph = new List<string>(); var labels = new List<string>(); int i = 0;
        foreach (var x in tracks.Where(x => x.t != null && x.t.Start >= 0))
        {
            i++;
            double off = videoStart == double.MaxValue ? 0 : videoStart - x.t!.Start;
            inputs += $" -ss {Math.Max(0, off):F3} -i \"{Path.Combine(dir, x.file)}\"";
            var delay = off < 0 ? $"adelay={(int)(-off * 1000)}:all=1," : "";
            graph.Add($"[{i}:a]{delay}{x.fx},aresample=48000,aformat=channel_layouts=stereo,asplit[m{i}][t{i}]");
            labels.Add($"[m{i}]");
        }
        var maps = "-map 0:v";
        if (i > 0)
        {
            graph.Add(string.Join("", labels) + $"amix=inputs={i}:normalize=0:duration=longest,alimiter=limit=0.89:level=false[mix]");
            maps += " -map \"[mix]\"" + string.Concat(Enumerable.Range(1, i).Select(n => $" -map \"[t{n}]\""));
            inputs += $" -filter_complex \"{string.Join(";", graph)}\"";
        }
        var output = Path.Combine(dir, "kayit." + format.Text);
        var r = await Run($"{inputs} {maps} -c:v copy -c:a aac -b:a 256k \"{output}\"");
        if (!r.ok) File.AppendAllText(Path.Combine(dir, "ffmpeg.log"), r.log);
        status.Text = r.ok ? "Kaydedildi: " + output : "Birleştirme başarısız. Ham dosyalar duruyor: " + dir;
    }

    async Task Tick()
    {
        micBar.Value = micTrack?.Peak ?? 0; sysBar.Value = sysTrack?.Peak ?? 0;
        if (video == null || busy) return;
        var warn = "";
        if (micTrack != null && (DateTime.UtcNow - micTrack.Last).TotalSeconds > 2) warn = "⚠ MİKROFONDAN VERİ GELMİYOR!";
        else if (micTrack?.Peak >= 0.99f) warn = "⚠ Mikrofon patlıyor, Windows'tan seviyeyi kıs.";
        warn += " " + (micTrack?.Error ?? sysTrack?.Error);
        status.Text = $"● KAYIT {clock.Elapsed:hh\\:mm\\:ss}";
        info.Text = stats + "\n" + warn;
        bool died = video.HasExited;
        // Ekran modu değişirse veya WAV sınırına yaklaşılırsa: kaydet, yeni parçaya geç
        if (died || clock.Elapsed.TotalHours >= 2)
        {
            bool again = clock.Elapsed.TotalSeconds > 10;
            await Toggle();
            if (again) await Toggle();
            else if (died) status.Text = "Görüntü alınamadı. Kayıt klasöründeki ffmpeg.log dosyasına bak.";
        }
    }
}
