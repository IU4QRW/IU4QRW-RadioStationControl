using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using DualRigControl.Localization;

namespace DualRigControl.Views;

/// <summary>
/// Il manuale utente: pagine HTML nella cartella «manuale» accanto al programma, aperte con il programma
/// predefinito del PC (il browser). Funziona senza Internet.
/// </summary>
public static class Manual
{
    public static string FileName => L.IsEnglish ? "manual-en.html" : "manuale-it.html";

    /// <summary>Il percorso del manuale nella lingua in uso, o null. In Visual Studio sta nella cartella del progetto.</summary>
    public static string? Find(string startFolder)
    {
        var folder = new DirectoryInfo(startFolder);
        for (var level = 0; level < 5 && folder != null; level++, folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, "manuale", FileName);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public static void Open(Window owner)
    {
        var path = Find(AppContext.BaseDirectory);
        if (path != null)
        {
            try
            {
                // Il percorso è quello di un file .html trovato accanto al programma, non un indirizzo scritto da altri.
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        }
        MessageBox.Show(owner, path == null ? L.T("Il manuale non è nella cartella del programma.")
            : L.F($"Non riesco ad aprire il file:\n{path}"), L.T("Manuale utente"));
    }
}
