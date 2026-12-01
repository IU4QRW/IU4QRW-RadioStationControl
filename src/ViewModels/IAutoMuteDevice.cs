namespace DualRigControl.ViewModels;

/// <summary>
/// Una radio con audio sul PC: sa se la sua scheda è quella aperta, così può tacere da sola quando non lo è
/// («Auto-muto»). Chi non lo sa resta «aperta» e non tace mai da sola.
/// </summary>
public interface IAutoMuteDevice
{
    /// <summary>Vero se la scheda di questa radio è quella aperta nella finestra principale.</summary>
    bool IsTabSelected { get; set; }
}
