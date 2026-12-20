using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Ft8Decoder;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
        Ft8Bench - banco di prova per il decoder FT8

          Ft8Bench gen <cartella> [--files 20] [--signals 15] [--snr -24:-4] [--seed 1] [--sim ft8sim.exe]
              Genera periodi FT8 simulati (banda affollata) con ft8sim di WSJT-X.
              Per ogni WAV scrive <nome>.truth.txt con i messaggi trasmessi.

          Ft8Bench run <cartella|file.wav ...> [--depth 3] [--jt9 C:\WSJT\wsjtx\bin\jt9.exe] [--no-jt9] [--repeat 1] [--threads N] [--profile] [-v]
              Decodifica con ft8wsjtx.dll, con il decoder C# (ManagedFt8Decoder) e con jt9.exe
              come riferimento; confronta numero di decodifiche, messaggi in comune e tempi.

          Ft8Bench selftest [--only decode,msg,ldpc,sync8,ft8b,sub,a7a8,tx,stream,cat,qso,ft4tx,ft4rx,ft4rt,q65tx,q65rx,q65rt,fst4tx,fst4rx,fst4rt,wsprtx,wsprrx,wsprrt] [--wav <cartella>] [--seed N] [--n N] [--threads N] [-v]
              Confronto bit per bit tra il port C# e le routine originali di WSJT-X nella DLL.
        """);
    return 0;
}

var opts = ParseOptions(args.Skip(1).ToArray(), out var positional);
return args[0] switch
{
    "gen" => Generate(positional, opts),
    "run" => Run(positional, opts),
    "selftest" => SelfTest.Run(opts),
    _ => Fail($"comando sconosciuto: {args[0]}")
};

// ---------------------------------------------------------------- gen
static int Generate(List<string> pos, Dictionary<string, string> o)
{
    if (pos.Count < 1) return Fail("specificare la cartella di uscita");
    var outDir = Path.GetFullPath(pos[0]);
    Directory.CreateDirectory(outDir);
    int files = int.Parse(o.GetValueOrDefault("files", "20"));
    int nsig = int.Parse(o.GetValueOrDefault("signals", "15"));
    var snrRange = o.GetValueOrDefault("snr", "-24:-4").Split(':').Select(double.Parse).ToArray();
    var rng = new Random(int.Parse(o.GetValueOrDefault("seed", "1")));
    var sim = o.GetValueOrDefault("sim") ?? FindUp(Path.Combine("native", "bin", "ft8sim.exe"))
              ?? throw new FileNotFoundException("ft8sim.exe non trovato: usare --sim");

    var work = Path.Combine(Path.GetTempPath(), "ft8bench-sim-" + Environment.ProcessId);
    Directory.CreateDirectory(work);
    const double bandwidthRatio = 2500.0 / 6000.0;
    try
    {
        for (int f = 0; f < files; f++)
        {
            int secs = f * 15;
            var name = $"{secs / 3600:00}{secs / 60 % 60:00}{secs % 60:00}";
            var mix = new double[WsjtxFt8Decoder.SamplesPerPeriod];
            var truth = new List<string>();
            var freqs = new List<double>();
            for (int s = 0; s < nsig; s++)
            {
                double f0;
                do f0 = 300 + rng.NextDouble() * 2500; while (freqs.Any(x => Math.Abs(x - f0) < 55));
                freqs.Add(f0);
                double dt = -0.3 + rng.NextDouble() * 1.0;
                double snr = snrRange[0] + rng.NextDouble() * (snrRange[1] - snrRange[0]);
                var msg = RandomMessage(rng);
                // segnale pulito (SNR 99 => niente rumore, picco normalizzato a 32767)
                var (sent, clean) = RunSim(sim, work, msg, f0, dt);
                double amp = Math.Sqrt(2 * bandwidthRatio) * Math.Pow(10, 0.05 * snr) / 32767.0;
                for (int i = 0; i < mix.Length; i++) mix[i] += amp * clean[i];
                truth.Add($"{snr,6:0.0} {dt,5:0.00} {f0,7:0.0}  {sent}");
            }
            // rumore gaussiano a varianza unitaria + guadagno 100, come ft8sim
            var pcm = new short[mix.Length];
            for (int i = 0; i < mix.Length; i++)
                pcm[i] = (short)Math.Clamp(Math.Round(100.0 * (mix[i] + Gauss(rng))), -32767, 32767);
            WriteWav(Path.Combine(outDir, name + ".wav"), pcm);
            File.WriteAllLines(Path.Combine(outDir, name + ".truth.txt"), truth);
            Console.WriteLine($"{name}.wav  {nsig} segnali");
        }
    }
    finally { Directory.Delete(work, true); }
    return 0;
}

static (string sent, short[] wave) RunSim(string sim, string work, string msg, double f0, double dt)
{
    var psi = new ProcessStartInfo(sim) { WorkingDirectory = work, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    foreach (var a in new[] { msg, f0.ToString("0.0"), dt.ToString("0.00"), "0", "0", "1", "99" }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var output = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    var m = Regex.Match(output, @"Decoded message: (.{37})");
    if (p.ExitCode != 0 || !m.Success) throw new InvalidOperationException($"ft8sim fallito per '{msg}':\n{output}");
    var wav = Path.Combine(work, "000000_000001.wav");
    var data = WavFile.ReadPcm16Mono12k(wav);
    File.Delete(wav);
    return (m.Groups[1].Value.Trim(), data);
}

static string RandomMessage(Random r)
{
    // Nominativi fittizi ma sintatticamente validi
    string Call()
    {
        string[] pfx = ["K1", "W9", "N2", "G4", "F5", "DL1", "I2", "IK4", "EA3", "JA1", "VK2", "PY2", "SP5", "OH2", "ON4", "PA3"];
        const string L = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        int n = r.Next(2, 4);
        return pfx[r.Next(pfx.Length)] + new string(Enumerable.Range(0, n).Select(_ => L[r.Next(26)]).ToArray());
    }
    string Grid() => $"{(char)('A' + r.Next(18))}{(char)('A' + r.Next(18))}{r.Next(10)}{r.Next(10)}";
    return r.Next(6) switch
    {
        0 => $"CQ {Call()} {Grid()}",
        1 => $"{Call()} {Call()} {Grid()}",
        2 => $"{Call()} {Call()} {r.Next(-24, 10):+00;-00}",
        3 => $"{Call()} {Call()} R{r.Next(-24, 10):+00;-00}",
        4 => $"{Call()} {Call()} RR73",
        _ => $"{Call()} {Call()} 73",
    };
}

static double Gauss(Random r)
{
    double u1 = 1.0 - r.NextDouble(), u2 = r.NextDouble();
    return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
}

static void WriteWav(string path, short[] pcm)
{
    using var w = new BinaryWriter(File.Create(path));
    int bytes = pcm.Length * 2;
    w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVE"u8);
    w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(12000); w.Write(24000); w.Write((short)2); w.Write((short)16);
    w.Write("data"u8); w.Write(bytes);
    foreach (var s in pcm) w.Write(s);
}

// ---------------------------------------------------------------- run
static int Run(List<string> pos, Dictionary<string, string> o)
{
    var wavs = pos.SelectMany(p => Directory.Exists(p)
            ? Directory.GetFiles(p, "*.wav").OrderBy(x => x, StringComparer.Ordinal).ToArray()
            : [p]).Select(p => Path.GetFullPath(p)).ToList();
    if (wavs.Count == 0) return Fail("nessun file WAV");
    int depth = int.Parse(o.GetValueOrDefault("depth", "3"));
    int repeat = int.Parse(o.GetValueOrDefault("repeat", "1"));
    bool verbose = o.ContainsKey("v");
    var jt9 = o.ContainsKey("no-jt9") ? null : o.GetValueOrDefault("jt9", @"C:\WSJT\wsjtx\bin\jt9.exe");
    if (jt9 != null && !File.Exists(jt9)) { Console.WriteLine($"jt9 non trovato ({jt9}): confronto disattivato"); jt9 = null; }

    Console.WriteLine($"ft8wsjtx.dll API {WsjtxFt8Decoder.NativeVersion}, {wavs.Count} file, depth {depth}");
    var options = new Ft8DecodeOptions { Depth = depth };
    var audio = wavs.Select(WavFile.ReadPcm16Mono12k).ToList();

    // warm-up: piani FFTW
    WsjtxFt8Decoder.Decode(audio[0], 0, options);

    var dll = new List<List<Ft8Decode>>();
    var times = new List<double>();
    var cs = new List<List<Ft8Decode>>();
    var profile = new Dictionary<string, double>();
    var csTimes = new List<double>();
    int misses = 0, threads = Environment.ProcessorCount;
    using (var warm = new ManagedFt8Decoder()) warm.Decode(audio[0], 0, options);
    for (int rep = 0; rep < repeat; rep++)
    {
        dll.Clear();
        for (int i = 0; i < wavs.Count; i++)
        {
            var sw = Stopwatch.StartNew();
            dll.Add(WsjtxFt8Decoder.Decode(audio[i], WavFile.UtcFromFileName(wavs[i]), options));
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        // decoder C#: una nuova istanza per ripetizione, stessa sequenza di periodi della DLL
        cs.Clear();
        using var managed = new ManagedFt8Decoder();
        if (o.TryGetValue("threads", out var th)) managed.MaxDegreeOfParallelism = int.Parse(th);
        if (o.ContainsKey("profile")) managed.Profile = profile;
        for (int i = 0; i < wavs.Count; i++)
        {
            var sw = Stopwatch.StartNew();
            cs.Add(managed.Decode(audio[i], WavFile.UtcFromFileName(wavs[i]), options));
            csTimes.Add(sw.Elapsed.TotalMilliseconds);
        }
        misses += managed.SpeculationMisses;
        threads = managed.MaxDegreeOfParallelism;
    }
    int sameAsDll = 0;
    for (int i = 0; i < wavs.Count; i++) if (cs[i].SequenceEqual(dll[i])) sameAsDll++;

    List<List<string>>? jt = null;
    double jtMs = 0;
    if (jt9 != null) (jt, jtMs) = RunJt9(jt9, wavs, depth);

    int totDll = 0, totJt = 0, totCommon = 0, totTruth = 0, truthDll = 0, truthJt = 0;
    Console.WriteLine();
    Console.WriteLine($"{"file",-16} {"DLL",4} {"jt9",4} {"comuni",6} {"solo DLL",8} {"solo jt9",8} {"verita'",7} {"DLL ok",6} {"jt9 ok",6} {"ms",7}");
    for (int i = 0; i < wavs.Count; i++)
    {
        var a = dll[i].Select(d => d.Message).ToHashSet();
        var b = jt != null ? jt[i].ToHashSet() : new HashSet<string>();
        var truthFile = Path.ChangeExtension(wavs[i], ".truth.txt");
        var truth = File.Exists(truthFile)
            ? File.ReadAllLines(truthFile).Select(l => Regex.Match(l, @"^\s*\S+\s+\S+\s+\S+\s+(.*)$").Groups[1].Value.Trim()).ToHashSet() : null;
        int common = a.Intersect(b).Count();
        totDll += a.Count; totJt += b.Count; totCommon += common;
        if (truth != null) { totTruth += truth.Count; truthDll += a.Intersect(truth).Count(); truthJt += b.Intersect(truth).Count(); }
        Console.WriteLine($"{Path.GetFileName(wavs[i]),-16} {a.Count,4} {(jt == null ? "-" : b.Count),4} {common,6} {a.Count - common,8} {(jt == null ? 0 : b.Count - common),8} " +
                          $"{truth?.Count.ToString() ?? "-",7} {(truth == null ? "-" : a.Intersect(truth).Count()),6} {(truth == null || jt == null ? "-" : b.Intersect(truth).Count()),6} {times[i],7:0.0}");
        if (verbose)
        {
            foreach (var d in dll[i]) Console.WriteLine($"     DLL  {d}{(truth != null && !truth.Contains(d.Message) ? "   <-- FALSA" : "")}");
            foreach (var m in b.Except(a)) Console.WriteLine($"     jt9  solo: {m}");
        }
    }
    Console.WriteLine(new string('-', 90));
    Console.WriteLine($"Decodifiche DLL: {totDll}   jt9: {(jt == null ? "-" : totJt)}   comuni: {totCommon}");
    if (totTruth > 0)
        Console.WriteLine($"Rispetto alla verita' ({totTruth} segnali): DLL {truthDll} ({100.0 * truthDll / totTruth:0.0}%)" +
                          (jt == null ? "" : $"   jt9 {truthJt} ({100.0 * truthJt / totTruth:0.0}%)"));
    Console.WriteLine($"Decoder C#: periodi identici alla DLL (tutti i campi) {sameAsDll}/{wavs.Count}");
    times.Sort();
    csTimes.Sort();
    Console.WriteLine($"Tempo DLL per periodo: media {times.Average():0.0} ms, mediana {times[times.Count / 2]:0.0} ms, max {times[^1]:0.0} ms");
    Console.WriteLine($"Tempo C#  per periodo: media {csTimes.Average():0.0} ms, mediana {csTimes[csTimes.Count / 2]:0.0} ms, max {csTimes[^1]:0.0} ms ({threads} thread, speculazioni rifatte {misses})");
    if (profile.Count > 0)
        Console.WriteLine("Profilo C# (ms/periodo): " + string.Join("  ", profile.OrderByDescending(kv => kv.Value)
            .Select(kv => $"{kv.Key} {kv.Value / (wavs.Count * repeat):0.0}")));
    if (jt != null) Console.WriteLine($"Tempo jt9 (processo unico, {wavs.Count} file): {jtMs:0} ms totali = {jtMs / wavs.Count:0.0} ms/periodo (incluso avvio)");
    return 0;
}

static (List<List<string>>, double) RunJt9(string jt9, List<string> wavs, int depth)
{
    var tmp = Path.Combine(Path.GetTempPath(), "ft8bench-jt9-" + Environment.ProcessId);
    Directory.CreateDirectory(tmp);
    var psi = new ProcessStartInfo(jt9) { WorkingDirectory = tmp, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    foreach (var a in new[] { "-8", "-d", depth.ToString(), "-a", tmp, "-t", tmp }) psi.ArgumentList.Add(a);
    foreach (var w in wavs) psi.ArgumentList.Add(w);
    var sw = Stopwatch.StartNew();
    using var p = Process.Start(psi)!;
    var lines = p.StandardOutput.ReadToEnd().Split('\n');
    p.WaitForExit();
    double ms = sw.Elapsed.TotalMilliseconds;
    try { Directory.Delete(tmp, true); } catch { }

    var result = new List<List<string>> { new() };
    foreach (var raw in lines)
    {
        var line = raw.TrimEnd('\r');
        if (line.StartsWith("<DecodeFinished>")) { result.Add([]); continue; }
        int k = line.IndexOf(" ~  ", StringComparison.Ordinal);
        if (k < 0) continue;
        var msg = Regex.Split(line[(k + 4)..].Trim(), @"\s{2,}")[0];   // toglie i marcatori AP (a1, a2, ...)
        result[^1].Add(msg);
    }
    while (result.Count > wavs.Count) result.RemoveAt(result.Count - 1);
    while (result.Count < wavs.Count) result.Add([]);
    return (result, ms);
}

// ---------------------------------------------------------------- util
static Dictionary<string, string> ParseOptions(string[] a, out List<string> positional)
{
    var d = new Dictionary<string, string>();
    positional = [];
    for (int i = 0; i < a.Length; i++)
    {
        if (a[i].StartsWith('-') && a[i].Length > 1 && !char.IsDigit(a[i][1]))
        {
            var key = a[i].TrimStart('-');
            bool nextIsValue = i + 1 < a.Length && (!a[i + 1].StartsWith('-') || (a[i + 1].Length > 1 && char.IsDigit(a[i + 1][1])));
            d[key] = nextIsValue ? a[++i] : "true";
        }
        else positional.Add(a[i]);
    }
    return d;
}

static string? FindUp(string relative)
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
    {
        var p = Path.Combine(dir.FullName, relative);
        if (File.Exists(p)) return p;
    }
    return null;
}

static int Fail(string msg) { Console.Error.WriteLine("Errore: " + msg); return 1; }
