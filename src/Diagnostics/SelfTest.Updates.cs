using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DualRigControl.Localization;
using DualRigControl.Storage;
using DualRigControl.Update;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove degli aggiornamenti dalle «Releases». GitHub e l'installer sono finti: nessuna rete.</summary>
public static partial class SelfTest
{
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new();
        public Dictionary<string, string> Redirects { get; } = new();
        public List<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!.ToString();
            lock (Asked) Asked.Add(address);
            if (Redirects.TryGetValue(address, out var next))
            {
                var moved = new HttpResponseMessage(HttpStatusCode.Found) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                moved.Headers.Location = new Uri(next);
                return Task.FromResult(moved);
            }
            var found = Files.TryGetValue(address, out var body);
            return Task.FromResult(new HttpResponseMessage(found ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            {
                Content = new ByteArrayContent(found ? body! : Array.Empty<byte>()),
            });
        }
    }

    private sealed class FakeInstaller : IInstallerProcess
    {
        public bool HasExited { get; set; }
        public void Dispose() { }
    }

    private const string TestRepository = "prova/archivio-pubblico";

    private static string ManifestJson(string version, byte[] installer, string? file = null, long? size = null, string? sha = null) =>
        $"{{\"version\":\"{version}\",\"file\":\"{file ?? $"IU4QRW-RadioStationControl-{version}-Setup.exe"}\"," +
        $"\"size\":{size ?? installer.Length},\"sha256\":\"{sha ?? Convert.ToHexString(SHA256.HashData(installer))}\"," +
        "\"notes\":{\"it\":\"Novità\",\"en\":\"News\"}}";

    /// <summary>Una release come la descrive l'elenco di GitHub.</summary>
    private static object FakeRelease(string version, bool beta, bool draft = false, bool complete = true) => new
    {
        tag_name = "v" + version, prerelease = beta, draft,
        assets = complete
            ? new[] { new { name = "ultima-versione.json" }, new { name = $"IU4QRW-RadioStationControl-{version}-Setup.exe" } }
            : new[] { new { name = "ultima-versione.json" } },
    };

    private static byte[] ReleaseList(params object[] releases) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(releases));

    /// <summary>Il manuale c'è nelle due lingue, con tutte le immagini, e ogni voce dell'indice porta a un capitolo.</summary>
    private static void TestManual()
    {
        Report.AppendLine("Manuale utente");
        var problems = new List<string>();
        var version = Common.AppInfo.Version;
        foreach (var language in new[] { L.Italian, L.English })
        {
            L.Use(language);
            var path = Views.Manual.Find(AppContext.BaseDirectory);
            L.Use(L.Italian);
            if (path == null) { problems.Add(language + ": manca"); continue; }
            var html = File.ReadAllText(path);
            var folder = Path.GetDirectoryName(path)!;
            foreach (Match link in Regex.Matches(html, "(?:src|href)=\"([^\"]+)\""))
            {
                var target = link.Groups[1].Value;
                if (target.Contains("://", StringComparison.Ordinal)) problems.Add($"{language}: collegamento esterno {target}");
                else if (target.StartsWith('#'))
                {
                    if (!html.Contains($"id=\"{target[1..]}\"", StringComparison.Ordinal)) problems.Add($"{language}: capitolo {target}");
                }
                else if (!File.Exists(Path.Combine(folder, target))) problems.Add($"{language}: file {target}");
            }
            // Le note di rilascio devono parlare della versione che si sta provando.
            if (!html.Contains($"<h3>{version} ", StringComparison.Ordinal)) problems.Add($"{language}: note della {version}");
        }
        Check(problems.Count == 0, "manuale in italiano e inglese, con immagini, indice e note della versione " + version +
                                   (problems.Count > 0 ? " (" + string.Join("; ", problems.Take(4)) + ")" : ""));
    }

    private static async Task TestUpdates()
    {
        Report.AppendLine("Aggiornamenti da GitHub (finto): versioni beta e stabili");
        var installer = RandomNumberGenerator.GetBytes(300_000);
        var good = ManifestJson("2.0.0", installer);
        Check(UpdateManifest.Parse(good) is { } parsed && parsed.Version == new Version(2, 0, 0) && parsed.NotesEnglish == "News" &&
              UpdateManifest.Parse(ManifestJson("2.0.0", installer, file: "altro.exe")) == null &&
              UpdateManifest.Parse(ManifestJson("2.0.0", installer, file: @"..\\IU4QRW-RadioStationControl-2.0.0-Setup.exe")) == null &&
              UpdateManifest.Parse(ManifestJson("2.0", installer)) == null &&
              UpdateManifest.Parse(ManifestJson("2.0.0", installer, size: UpdateManifest.MaxInstallerBytes + 1)) == null &&
              UpdateManifest.Parse(ManifestJson("2.0.0", installer, sha: "abc")) == null &&
              UpdateManifest.Parse("{ rotto") == null && UpdateManifest.Parse("[1]") == null,
            "file di versione: accettato solo se numero, nome, dimensione e impronta sono quelli attesi");
        Check(UpdateService.IsValidRepository(UpdateService.DefaultRepository) && UpdateService.IsValidRepository(TestRepository) &&
              !UpdateService.IsValidRepository("a/../b") && !UpdateService.IsValidRepository("https://evil/x") &&
              !UpdateService.IsValidRepository("solo-uno") && !UpdateService.IsValidRepository("a/b?x=1") &&
              !UpdateService.IsValidRepository("a/..") &&
              UpdateService.ListUri(TestRepository).ToString() == "https://api.github.com/repos/prova/archivio-pubblico/releases?per_page=30" &&
              UpdateService.DownloadUri(TestRepository, "v2.0.0", "x").ToString() ==
                  "https://github.com/prova/archivio-pubblico/releases/download/v2.0.0/x",
            "solo «proprietario/nome», e solo indirizzi di GitHub costruiti dal programma");
        var parsedList = UpdateService.ParseReleases(Encoding.UTF8.GetString(ReleaseList(
            FakeRelease("1.0.0", false), FakeRelease("3.0.0", false, draft: true), FakeRelease("4.0.0", false, complete: false),
            new { tag_name = "../5.0.0", prerelease = false, draft = false, assets = Array.Empty<object>() },
            FakeRelease("2.0.0", true))));
        Check(parsedList is [{ Tag: "v1.0.0", IsBeta: false }, { Tag: "v2.0.0", IsBeta: true }] &&
              UpdateService.ParseReleases("{}") == null && UpdateService.ParseReleases("rotto") == null,
            "bozze, release senza installer ed etichette strane non contano; «pre-release» vuol dire beta");

        var github = new FakeGitHub();
        var list = UpdateService.ListUri(TestRepository).ToString();
        string Asset(string version, string file) => UpdateService.DownloadUri(TestRepository, "v" + version, file).ToString();
        var manifestAddress = Asset("2.0.0", UpdateManifest.ManifestName);
        var fileAddress = Asset("2.0.0", UpdateManifest.InstallerName(new Version(2, 0, 0)));
        using var service = new UpdateService(github);
        var missing = await service.CheckAsync(TestRepository, new Version(1, 13, 0), false);
        github.Files[list] = ReleaseList(FakeRelease("2.0.0", true), FakeRelease("1.13.0", true));
        github.Files[manifestAddress] = Encoding.UTF8.GetBytes("﻿" + good);
        var onlyBeta = await service.CheckAsync(TestRepository, new Version(1, 13, 0, 0), false);
        var beta = await service.CheckAsync(TestRepository, new Version(1, 13, 0, 0), true);
        Check(missing.State == UpdateState.NotPublished && onlyBeta is { State: UpdateState.NoStable, Installed: ReleaseChannel.Beta } &&
              beta is { State: UpdateState.Available, Release.IsBeta: true, Installed: ReleaseChannel.Beta },
            "di base si ignorano le beta: si vedono solo se richieste");

        github.Files[list] = ReleaseList(FakeRelease("3.0.0", true), FakeRelease("2.0.0", false), FakeRelease("1.13.0", false));
        var stable = await service.CheckAsync(TestRepository, new Version(1, 13, 0), false);
        var same = await service.CheckAsync(TestRepository, new Version(2, 0, 0, 0), false);
        var newerThanStable = await service.CheckAsync(TestRepository, new Version(2, 5, 0), false);
        Check(stable is { State: UpdateState.Available, Release: { IsBeta: false, Tag: "v2.0.0" }, Installed: ReleaseChannel.Stable } &&
              same.State == UpdateState.UpToDate && newerThanStable.State == UpdateState.UpToDate,
            "senza beta si propone l'ultima stabile, e non si torna mai a una versione più vecchia");

        // L'elenco delle release di GitHub può essere in ritardo: una release appena pubblicata si trova dalle etichette.
        var lagging = new FakeGitHub();
        lagging.Files[list] = ReleaseList(FakeRelease("1.13.0", true));
        lagging.Files[UpdateService.TagsUri(TestRepository).ToString()] =
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new object[] { new { name = "v2.0.0" }, new { name = "v1.13.0" }, new { name = "prova" } }));
        lagging.Files[UpdateService.ReleaseByTagUri(TestRepository, "v2.0.0").ToString()] =
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(FakeRelease("2.0.0", true)));
        lagging.Files[manifestAddress] = Encoding.UTF8.GetBytes(good);
        using var laggingService = new UpdateService(lagging);
        var late = await laggingService.CheckAsync(TestRepository, new Version(1, 13, 0), true);
        var lateStable = await laggingService.CheckAsync(TestRepository, new Version(1, 13, 0), false);
        var lateNothing = await laggingService.CheckAsync(TestRepository, new Version(2, 0, 0), true);
        lagging.Files.Remove(UpdateService.ReleaseByTagUri(TestRepository, "v2.0.0").ToString());
        var lateBroken = await laggingService.CheckAsync(TestRepository, new Version(1, 13, 0), true);
        Check(late is { State: UpdateState.Available, Release.Tag: "v2.0.0", Release.IsBeta: true } && lateStable.State == UpdateState.NoStable &&
              lateNothing.State == UpdateState.UpToDate && lateBroken.State == UpdateState.UpToDate,
            "se l'elenco delle release è in ritardo, la versione nuova si trova dalle etichette (e senza beta non si propone una beta)");

        github.Files[manifestAddress] = Encoding.UTF8.GetBytes(ManifestJson("2.0.1", installer));
        var wrongVersion = await service.CheckAsync(TestRepository, new Version(1, 0, 0), false);
        github.Files[manifestAddress] = new byte[UpdateManifest.MaxManifestBytes + 10];
        var huge = await service.CheckAsync(TestRepository, new Version(1, 0, 0), false);
        github.Files[manifestAddress] = Encoding.UTF8.GetBytes(good);
        github.Redirects[manifestAddress] = "https://example.com/ultima-versione.json";
        var elsewhere = await service.CheckAsync(TestRepository, new Version(1, 0, 0), false);
        github.Redirects[manifestAddress] = "https://release-assets.githubusercontent.com/m";
        github.Files["https://release-assets.githubusercontent.com/m"] = Encoding.UTF8.GetBytes(good);
        var followed = await service.CheckAsync(TestRepository, new Version(1, 0, 0), false);
        Check(wrongVersion.State == UpdateState.Failed && huge.State == UpdateState.Failed && elsewhere.State == UpdateState.Failed &&
              !github.Asked.Any(a => a.Contains("example.com")) && followed.State == UpdateState.Available,
            "file di versione sbagliato o troppo grande rifiutato; reindirizzamenti solo verso GitHub");
        github.Redirects.Clear();

        var folder = Path.Combine(Path.GetTempPath(), "iu4qrw-aggiornamento-" + Guid.NewGuid().ToString("N"));
        try
        {
            var manifest = UpdateManifest.Parse(good)!;
            var altered = (byte[])installer.Clone();
            altered[1000] ^= 1;
            github.Files[fileAddress] = altered;
            var refused = await service.DownloadAsync(TestRepository, "v2.0.0", manifest, folder);
            github.Files[fileAddress] = installer.Concat(new byte[10]).ToArray();
            var longer = await service.DownloadAsync(TestRepository, "v2.0.0", manifest, folder);
            github.Redirects[fileAddress] = "http://objects.githubusercontent.com/f";
            var unsafeAddress = await service.DownloadAsync(TestRepository, "v2.0.0", manifest, folder);
            github.Redirects.Clear();
            var nothing = Directory.Exists(folder) ? Directory.GetFiles(folder).Length : 0;
            github.Files[fileAddress] = installer;
            var fine = await service.DownloadAsync(TestRepository, "v2.0.0", manifest, folder);
            Check(refused.Path == null && longer.Path == null && unsafeAddress.Path == null && nothing == 0 && fine.Path != null &&
                  File.ReadAllBytes(fine.Path!).SequenceEqual(installer),
                "installer alterato, più lungo o da un indirizzo non sicuro: niente file; quello giusto resta");

            var preferences = new Preferences { UpdateRepository = TestRepository };
            using var program = new ProgramViewModel(preferences, new UpdateService(github), new Version(1, 13, 0), folder)
                { RetryEvery = TimeSpan.FromMilliseconds(50) };
            var asked = 0;
            var answer = false;
            var exits = 0;
            var ready = 0;
            var commands = new List<string>();
            var consent = true;
            program.Confirm = (_, _) => { asked++; return answer; };
            program.ExitRequested = () => exits++;
            program.ReadyToInstall += _ => ready++;
            program.StartInstaller = (file, parameters) =>
            {
                commands.Add(parameters);
                var process = new FakeInstaller();
                // Con il consenso l'installer scrive il file di segnale; negandolo si chiude senza.
                if (consent) File.WriteAllText(Regex.Match(parameters, "/AGGIORNA=\"([^\"]+)\"").Groups[1].Value, "ok");
                else process.HasExited = true;
                return process;
            };
            Check(preferences is { UpdateMode: UpdateMode.Notify, IncludeBetaVersions: false, CheckUpdatesAtStartup: true } &&
                  program.IsNotifyOnly && !program.IncludeBeta,
                "di base: controllo all'avvio, solo avviso, solo versioni stabili");
            await program.AutomaticAsync(giveUpAfter: null);
            var notified = program.HasUpdate && program.CanInstall && commands.Count == 0 && asked == 0 &&
                           program.InstalledChannelText.Length > 0;
            var declined = !await program.InstallAsync(ask: true) && commands.Count == 0;
            answer = true;
            consent = false;
            var denied = !await program.InstallAsync(ask: true) && exits == 0 &&
                         program.Status.Contains("annullata", StringComparison.Ordinal);
            consent = true;
            program.Relaunch = () => "--stazione --avvia";
            var done = await program.InstallAsync(ask: true) && exits == 1;
            Check(notified && declined && denied && done && asked == 3 &&
                  commands[^1].Contains("/SILENT", StringComparison.Ordinal) &&
                  commands[^1].Contains("/RIAVVIA=\"--stazione --avvia\"", StringComparison.Ordinal),
                "«Solo avviso» non installa nulla; «Scarica e installa» chiede conferma e rispetta il no di Windows");

            program.IsDownloadThenAsk = true;
            commands.Clear();
            exits = asked = 0;
            answer = false;
            await program.AutomaticAsync(giveUpAfter: TimeSpan.FromMinutes(10));
            var askedOnBase = ready == 1 && asked == 1 && commands.Count == 0 && File.Exists(fine.Path!);
            program.IsStation = true;
            await program.AutomaticAsync(giveUpAfter: null);
            Check(askedOnBase && ready == 2 && asked == 1 && commands.Count == 0,
                "«Scarica e chiedi»: sulla base chiede, nella stazione avvisa soltanto");

            program.IsStation = false;
            var busy = "radio in trasmissione";
            program.Blocked = () => busy;
            program.IsAutomatic = true;
            exits = asked = 0;
            var automatic = program.AutomaticAsync(giveUpAfter: null);
            await Task.Delay(400);
            var waited = commands.Count == 0 && exits == 0;
            busy = null!;
            await Task.WhenAny(automatic, Task.Delay(5000));
            Check(waited && commands.Count == 1 && exits == 1 && asked == 0,
                "automatico: aspetta che nessuno trasmetta, poi installa senza domande");

            // Nella stazione remota: ogni controllo si annota, e un aggiornamento automatico che non parte si segnala.
            var checks = new List<string>();
            var attention = new List<string>();
            program.CheckFinished += text => checks.Add(text);
            program.Attention += text => attention.Add(text);
            program.IsStation = true;
            program.IsAutomatic = true;
            consent = false;
            exits = 0;
            await program.AutomaticAsync(giveUpAfter: null);
            var signalled = attention.Count == 1 && checks.Count == 1 && exits == 0 && attention[0].Contains("annullata", StringComparison.Ordinal);
            consent = true;
            Check(signalled && preferences.LastUpdateCheckUtc is { } last && DateTime.UtcNow - last < TimeSpan.FromMinutes(2) &&
                  program.LastCheckText.Contains("Ultimo controllo", StringComparison.Ordinal),
                "stazione remota: l'ora dell'ultimo controllo si vede e si salva; se l'installazione automatica non parte lo dice");

            // Ogni quanto la stazione cerca una versione nuova: si sceglie, mai meno di un'ora, e si salva.
            var changes = 0;
            program.IntervalChanged += () => changes++;
            var byDefault = program.CheckIntervalHours == 6 && program.CheckInterval == TimeSpan.FromHours(6) &&
                            program.CheckScheduleText.Contains("ogni 6 ore", StringComparison.Ordinal);
            program.CheckIntervalHours = 1;
            var hourly = preferences.UpdateCheckHours == 1 && program.CheckInterval == TimeSpan.FromHours(1) && changes == 1;
            program.CheckIntervalHours = 0;
            var onlyAtStart = program.CheckInterval == null && program.CheckScheduleText.Contains("solo all'avvio", StringComparison.Ordinal) && changes == 2;
            program.CheckIntervalHours = 7;
            program.CheckIntervalHours = -1;
            var refusedValues = program.CheckIntervalHours == 0 && changes == 2;
            program.CheckIntervalHours = 48;
            var choices = program.CheckIntervalChoices;
            var saved = Preferences.Migrate(new Preferences { UpdateCheckHours = 48 }).UpdateCheckHours == 48 &&
                        Preferences.Migrate(new Preferences { UpdateCheckHours = 0 }).UpdateCheckHours == 0 &&
                        Preferences.Migrate(new Preferences { UpdateCheckHours = 5 }).UpdateCheckHours == 6;
            Check(byDefault && hourly && onlyAtStart && refusedValues && preferences.UpdateCheckHours == 48 && changes == 3 && saved &&
                  choices.Count == 8 && choices.Where(c => c.Hours > 0).Min(c => c.Hours) == 1 && choices[0].Label.Contains("avvio", StringComparison.Ordinal),
                "tempo fra i controlli: di base 6 ore, a scelta da 1 a 48 ore o solo all'avvio; valori non ammessi rifiutati");
            program.CheckIntervalHours = 6;
            program.IsStation = false;

            program.IncludeBeta = true;
            var cleared = !program.HasUpdate;
            await program.CheckAsync();
            var seesBeta = program.Available is { } seen && seen.Version == new Version(2, 0, 0) || program.Status.Length > 0;
            program.CheckAtStartup = false;
            github.Asked.Clear();
            await program.AutomaticAsync(giveUpAfter: null);
            program.Repository = "https://github.com/altro/archivio.git";
            var cleaned = program.Repository == "altro/archivio" && !program.HasUpdate;
            program.Repository = "non valido";
            Check(cleared && seesBeta && github.Asked.Count == 0 && cleaned && program.Repository == "altro/archivio",
                "con il controllo spento non si contatta nulla; l'archivio scritto male non si salva");

            // Solo beta su GitHub: chi non ha mai scelto riceve comunque la beta; chi ha scelto «no» no.
            var onlyBetas = new FakeGitHub();
            onlyBetas.Files[list] = ReleaseList(FakeRelease("2.0.0", true), FakeRelease("1.13.0", true));
            onlyBetas.Files[manifestAddress] = Encoding.UTF8.GetBytes(good);
            var untouched = new Preferences { UpdateRepository = TestRepository };
            using var betaOnly = new ProgramViewModel(untouched, new UpdateService(onlyBetas), new Version(1, 13, 0), folder);
            var offered = await betaOnly.CheckAsync();
            var untouchedStays = !betaOnly.IncludeBeta && !untouched.IncludeBetaChosen;
            var declinedPreferences = new Preferences { UpdateRepository = TestRepository };
            using var betaDeclined = new ProgramViewModel(declinedPreferences, new UpdateService(onlyBetas), new Version(1, 13, 0), folder);
            betaDeclined.IncludeBeta = true;
            betaDeclined.IncludeBeta = false;
            var notOffered = await betaDeclined.CheckAsync();
            Check(offered == UpdateState.Available && untouchedStays && declinedPreferences.IncludeBetaChosen && notOffered == UpdateState.NoStable,
                "se su GitHub ci sono solo beta, chi non ha mai scelto riceve comunque la nuova versione; chi ha scelto di non riceverle no");

            var old = Preferences.Migrate(new Preferences
                { InstallUpdatesAutomatically = true, UpdateRepository = "IU4QRW/IU4QRW-RadioStationControl-public" });
            Check(old is { UpdateMode: UpdateMode.Automatic, InstallUpdatesAutomatically: false } &&
                  old.UpdateRepository == UpdateService.DefaultRepository, "le scelte della 1.12 sono riportate");
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }
}
