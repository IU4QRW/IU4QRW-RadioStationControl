using System.IO;
using DualRigControl.Storage;

namespace DualRigControl.Digital;

/// <summary>
/// Piccoli registri per capire che cosa chiedono i programmi collegati. Restano solo su questo PC, e non crescono
/// oltre qualche centinaio di KB.
/// </summary>
public static class SmallLog
{
    private const int MaximumBytes = 200_000;
    private static readonly object Gate = new();

    public static string PathOf(string name) => Path.Combine(Store.Folder, name);

    public static void Write(string name, string line)
    {
        if (Store.ReadOnly) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Store.Folder);
                var path = PathOf(name);
                var file = new FileInfo(path);
                if (file.Exists && file.Length > MaximumBytes)
                {
                    var lines = File.ReadAllLines(path);
                    File.WriteAllLines(path, lines[(lines.Length / 2)..]);
                }
                // Ciò che arriva da fuori non deve poter andare a capo o confondere il registro.
                var clean = new string(line.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {clean}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Che cosa chiede un programma TCI e che cosa arriva in trasmissione, per capire dove si perde l'audio.</summary>
public static class TciLog
{
    public static void Write(string line) => SmallLog.Write("tci-trasmissione.log", line);
}
