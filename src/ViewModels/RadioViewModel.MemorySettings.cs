using DualRigControl.Civ;
using DualRigControl.Storage;

namespace DualRigControl.ViewModels;

/// <summary>
/// Le impostazioni salvate con una memoria sul PC. Restano fuori volume, VOX, break-in, accordatore e blocco: non
/// appartengono a una frequenza.
/// </summary>
public sealed partial class RadioViewModel
{
    /// <summary>Il codice DTCS, che si salva e si rimette insieme al tono.</summary>
    private const string DtcsSetting = "DTCS";

    private (string Key, RadioParam? Param)[] MemorySettings() => new (string, RadioParam?)[]
    {
        ("SQL", Squelch), ("RF", RfGain), ("PRE", Preamp), ("ATT", Attenuator), ("AGC", Agc), ("AGCT", AgcTime),
        ("WIDTH", FilterWidth), ("SHAPE", FilterShape), ("PBT1", PbtInner), ("PBT2", PbtOuter),
        ("NB", NoiseBlanker), ("NBL", NoiseBlankerLevel), ("NR", NoiseReduction), ("NRL", NoiseReductionLevel),
        ("ANF", AutoNotch), ("MNF", ManualNotch), ("NOTCH", NotchPosition), ("NOTCHW", NotchWidth), ("IP", IpPlus),
        ("APF", AudioPeakFilter), ("TPF", TwinPeakFilter), ("AFC", Afc), ("PWR", RfPower), ("MIC", MicGain),
        ("COMP", Compressor), ("COMPL", CompressorLevel), ("SSBBW", SsbBandwidth), ("KEY", KeySpeed), ("PITCH", CwPitch),
        ("DSQ", DigitalSquelch), ("RIT", Rit), ("DTX", DeltaTx), ("RITHZ", RitOffset),
    };

    /// <summary>Vero se in quel modo l'impostazione ha un senso.</summary>
    private static bool Applies(string key, string mode)
    {
        var ssb = mode is "LSB" or "USB";
        var cw = mode.StartsWith("CW", StringComparison.Ordinal);
        var fm = mode is "FM" or "DV" or "WFM";
        return key switch
        {
            "WIDTH" or "PBT1" or "PBT2" => !fm,
            "SHAPE" => ssb || cw,
            "APF" or "KEY" or "PITCH" => cw,
            "TPF" => mode.StartsWith("RTTY", StringComparison.Ordinal),
            "COMP" or "COMPL" or "SSBBW" => ssb,
            "MIC" => ssb || fm || mode == "AM",
            "AFC" => fm,
            "DSQ" => mode == "DV",
            _ => true,
        };
    }

    private Dictionary<string, int>? CaptureSettings(int toneType)
    {
        var result = new Dictionary<string, int>();
        foreach (var (key, param) in MemorySettings())
            if (param?.Snapshot is { } value && Applies(key, ModeName)) result[key] = value;
        if (toneType == 3 && DtcsCode != null) result[DtcsSetting] = DtcsCode.Selected.Code;
        return result.Count == 0 ? null : result;
    }

    /// <summary>Dopo sintonia, modo e toni: le altre impostazioni della memoria.</summary>
    private void ApplySettings(PcMemory memory)
    {
        if (memory.Settings is not { } settings) return;
        var mode = ModeNameOf(memory.Mode);
        foreach (var (key, param) in MemorySettings())
            if (param != null && settings.TryGetValue(key, out var value) && Applies(key, mode)) param.Restore(value);
    }

    private string? DescribeSettings(PcMemory memory)
    {
        if (memory.Settings is not { } settings) return null;
        var mode = ModeNameOf(memory.Mode);
        var lines = MemorySettings()
            .Where(s => s.Param != null && settings.ContainsKey(s.Key))
            .Select(s => $"{s.Param!.Label}: " + s.Key switch
            {
                // La larghezza e il tempo dell'AGC dipendono dal modo della memoria, non da quello di adesso.
                "WIDTH" => $"{Scales.FilterWidthHz(settings[s.Key], mode)} Hz",
                "AGCT" => Scales.AgcTime(settings[s.Key], mode),
                _ => s.Param!.Format(settings[s.Key]),
            })
            .ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }
}
