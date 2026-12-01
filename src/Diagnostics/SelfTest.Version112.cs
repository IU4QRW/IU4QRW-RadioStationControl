using System.Text.RegularExpressions;
using System.Windows.Threading;
using DualRigControl.Civ;
using DualRigControl.Geo;
using DualRigControl.Localization;
using DualRigControl.Storage;
using DualRigControl.ViewModels;

namespace DualRigControl.Diagnostics;

/// <summary>Prove delle due lingue (dalla 1.12).</summary>
public static partial class SelfTest
{
    private static void TestLanguages(Dispatcher dispatcher)
    {
        Report.AppendLine("Italiano e inglese");
        var english = L.EnglishTexts;
        static string Holes(string s) => string.Join(",",
            Regex.Matches(s.Replace("{{", "").Replace("}}", ""), @"\{(\d+)[^}]*\}").Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x));
        var broken = new List<string>();
        var arguments = Enumerable.Range(0, 12).Select(i => (object)i).ToArray();
        foreach (var (italian, translation) in english)
        {
            if (Holes(italian) != Holes(translation)) broken.Add(italian);
            else if (Holes(italian).Length > 0)
            {
                try { _ = string.Format(translation, arguments); }
                catch (FormatException) { broken.Add(italian); }
            }
        }
        Check(english.Count > 1200 && broken.Count == 0,
            $"{english.Count} testi in inglese, con gli stessi valori al posto giusto" +
            (broken.Count > 0 ? " (da correggere: " + string.Join(" | ", broken.Take(3)) + ")" : ""));
        Check(L.Language == L.Italian && L.T("Collega") == "Collega", "di base il programma è in italiano");

        L.Use(L.English);
        try
        {
            var number = 7;
            var unknown = "testo senza traduzione";
            Check(L.T("Collega") == "Connect" && L.F($"Canale {number} cancellato.") == "Channel 7 erased." &&
                  L.T(unknown) == unknown, "in inglese i testi, anche con valori dentro");
            // Molte frasi sono pezzi uniti: gli spazi alle estremità devono essere quelli dell'italiano.
            var glued = L.EnglishTexts.Where(t => t.Key.Trim().Length > 0 &&
                (t.Key.Length - t.Key.TrimStart().Length != t.Value.Length - t.Value.TrimStart().Length ||
                 t.Key.Length - t.Key.TrimEnd().Length != t.Value.Length - t.Value.TrimEnd().Length)).Count();
            Check(glued == 0, "nessuna frase inglese incollata alla successiva");
            var countries = WorldMap.Countries;
            Check(WorldMap.At(new GeoPoint(35.68, 139.69)) is { Shown: "Japan", Name: "Giappone" } &&
                  countries.Count(c => c.EnglishName.Length > 0) == countries.Count, "mappa con i nomi inglesi");

            var app = new AppSettings { Devices = new() };
            using var radio = new RadioViewModel(RadioProfile.Ic9700(), new RadioSettings { Port = RadioViewModel.LanPort }, app, dispatcher)
                { AudioEnabled = false };
            var yaesu = DeviceCatalog.Create(DeviceKind.Ft991a, app.Devices);
            using var tab = new YaesuViewModel(yaesu, app, dispatcher) { AudioEnabled = false };
            var memory = tab.RadioMemories[0];
            var ports = radio.Ports.Select(p => p.ToString() ?? "").ToList();
            Check(radio.ConnectText == "Connect" && tab.ConnectText == "Connect" && memory.Tag == "to be read" &&
                  radio.HelpText.Contains("NETWORK CONNECTION", StringComparison.Ordinal) &&
                  tab.HelpText.Contains("SSB: set", StringComparison.Ordinal) == false &&
                  tab.HelpText.Contains("SSB: SSB MIC SELECT = REAR and", StringComparison.Ordinal),
                "schede delle radio in inglese; ciò che si salva resta com'era (" + ports.Count + " porte)");

            // Gli stessi controlli di posizione delle barre, in inglese: le scritte più lunghe non spostano nulla.
            TestAlignment(dispatcher);
        }
        finally { L.Use(L.Italian); }
    }
}
