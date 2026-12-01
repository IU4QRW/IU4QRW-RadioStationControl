namespace DualRigControl.Common;

/// <summary>Il nome e la versione del programma (dal numero scritto nel progetto).</summary>
public static class AppInfo
{
    public const string Name = "IU4QRW Radio station Control";

    public static string Version { get; } = typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "";

    /// <summary>Per la barra del titolo delle finestre, per esempio «IU4QRW Radio station Control 1.11.0».</summary>
    public static string Title(string window = Name) => Version.Length > 0 ? $"{window} {Version}" : window;
}
