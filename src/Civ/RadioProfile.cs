using DualRigControl.Localization;

namespace DualRigControl.Civ;

public sealed record ModeDef(string Name, byte Code);

public sealed record BandDef(string Name, long Low, long High, long Default, byte DefaultMode);

public sealed record MemoryGroupDef(string Name, int Code)
{
    /// <summary>I canali del gruppo, quando non sono quelli normali (le chiamate dell'IC-705).</summary>
    public string[]? Labels { get; init; }
}

/// <summary>Ciò che distingue una radio dall'altra.</summary>
public sealed class RadioProfile
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Subtitle { get; init; }
    public required byte DefaultAddress { get; init; }
    /// <summary>Altri indirizzi che «Rileva» prova se la radio non risponde a quello previsto.</summary>
    public byte[] AlternateAddresses { get; init; } = Array.Empty<byte>();
    /// <summary>Correzione sulla lettura grezza dello strumento di potenza.</summary>
    public double PowerMeterFactor { get; init; } = 1.0;
    public required ModeDef[] Modes { get; init; }
    public required BandDef[] Bands { get; init; }
    public required (long Low, long High)[] Coverage { get; init; }
    public required MemoryGroupDef[] MemoryGroups { get; init; }
    public bool IsVhfUhf { get; init; }
    /// <summary>La radio ha la presa di rete (collegamento LAN).</summary>
    public bool HasLan { get; init; } = true;
    public bool HasTuner { get; init; }
    public bool HasDeltaTx { get; init; }
    public bool HasDuplex { get; init; }
    public bool HasDtcs { get; init; }
    public bool HasDualReceiver { get; init; }
    public int MemoryNameLength { get; init; }
    public int LastMemoryChannel { get; init; }
    public byte AttenuatorValue { get; init; }
    public byte[] IpPlusCommand { get; init; } = Array.Empty<byte>();
    /// <summary>Voce del menu SET «Time-Out Timer» della radio.</summary>
    public byte[] TimeOutTimerCommand { get; init; } = Array.Empty<byte>();
    /// <summary>Potenza massima fissa (le radio portatili); 0 = secondo la banda, come le radio da 100 W.</summary>
    public int MaximumWatts { get; init; }
    /// <summary>La radio ha il filtro audio APF (16 32).</summary>
    public bool HasAudioPeakFilter { get; init; } = true;
    /// <summary>La radio ha l'AFC (16 4A).</summary>
    public bool HasAfc { get; init; }
    /// <summary>Tensione e corrente lette con la scala delle radio alimentate a batteria (IC-705).</summary>
    public bool PortableSupply { get; init; }
    /// <summary>Byte del gruppo davanti al numero di canale: 0 (IC-7300), 1 (IC-9700), 2 (IC-705).</summary>
    public int MemoryGroupBytes { get; init; }
    /// <summary>Canali con duplex, DTCS e indicativi D-STAR (IC-9700 e IC-705).</summary>
    public bool LongMemory { get; init; }
    /// <summary>Con <see cref="LongMemory"/>: dopo il blocco di ricezione c'è quello di trasmissione (IC-705).</summary>
    public bool MemoryHasTransmitSide { get; init; }
    public int FirstMemoryChannel { get; init; } = 1;
    /// <summary>Con memorie normali (non lunghe): il canale ha un solo blocco di frequenza, senza quello di trasmissione (IC-7760).</summary>
    public bool MemorySingleSide { get; init; }
    /// <summary>Scritta dell'attenuatore, quando non è quella solita (20 dB in HF, 10 dB in VHF/UHF).</summary>
    public string? AttenuatorLabel { get; init; }
    /// <summary>Tensione e corrente lette con la scala del finale a 48 V dell'IC-7760.</summary>
    public bool DeckSupply { get; init; }

    public ModeDef? Mode(byte code) => Modes.FirstOrDefault(m => m.Code == code);

    public string ModeName(byte code) => Mode(code)?.Name ?? $"?{code:X2}";

    public BandDef? BandFor(long hz) => Bands.FirstOrDefault(b => hz >= b.Low && hz <= b.High);

    public bool CanReceive(long hz) => Coverage.Any(c => hz >= c.Low && hz <= c.High);

    public string ChannelLabel(int channel)
    {
        // L'IC-705 numera i canali di ogni gruppo da 00 a 99.
        if (FirstMemoryChannel == 0) return channel.ToString("00");
        if (!IsVhfUhf) return channel switch { 100 => "P1", 101 => "P2", _ => channel.ToString("000") };
        return channel.ToString("000");
    }

    public int MaxPowerWatts(long hz)
    {
        if (MaximumWatts > 0) return MaximumWatts;
        // In 4 m la potenza indicata è dimezzata: il massimo dell'IC-7300 è 50 W.
        if (!IsVhfUhf) return hz is >= 70_000_000 and <= 70_500_000 ? 50 : 100;
        return hz >= 1_000_000_000 ? 10 : hz >= 400_000_000 ? 75 : 100;
    }

    private static readonly ModeDef[] CommonModes =
    {
        new("LSB", 0x00), new("USB", 0x01), new("CW", 0x03), new("CW-R", 0x07),
        new("RTTY", 0x04), new("RTTY-R", 0x08), new("AM", 0x02), new("FM", 0x05),
    };

    // IC-7300MK2. L'identificativo interno resta "ic7300" per non perdere impostazioni e memorie già salvate.
    public static RadioProfile Ic7300() => new()
    {
        Id = "ic7300",
        Name = "IC-7300MK2",
        Subtitle = "HF · 50 · 70 MHz",
        // Dal manuale CI-V dell'IC-7300MK2. «Rileva» prova anche 94h.
        DefaultAddress = 0xB6,
        AlternateAddresses = new byte[] { 0x94 },
        PowerMeterFactor = 0.87,
        Modes = CommonModes,
        // Limiti di banda IARU Regione 1 (Italia).
        Bands = new[]
        {
            new BandDef("160", 1_810_000, 2_000_000, 1_840_000, 0x00),
            new BandDef("80", 3_500_000, 3_800_000, 3_650_000, 0x00),
            new BandDef("60", 5_351_500, 5_366_500, 5_357_000, 0x01),
            new BandDef("40", 7_000_000, 7_200_000, 7_100_000, 0x00),
            new BandDef("30", 10_100_000, 10_150_000, 10_120_000, 0x03),
            new BandDef("20", 14_000_000, 14_350_000, 14_200_000, 0x01),
            new BandDef("17", 18_068_000, 18_168_000, 18_130_000, 0x01),
            new BandDef("15", 21_000_000, 21_450_000, 21_250_000, 0x01),
            new BandDef("12", 24_890_000, 24_990_000, 24_950_000, 0x01),
            new BandDef("10", 28_000_000, 29_700_000, 28_500_000, 0x01),
            new BandDef("6", 50_000_000, 52_000_000, 50_150_000, 0x01),
            new BandDef("4", 70_000_000, 70_500_000, 70_200_000, 0x01),
        },
        Coverage = new (long, long)[] { (30_000, 74_800_000) },
        MemoryGroups = new[] { new MemoryGroupDef(L.T("Memorie"), 0) },
        HasTuner = true,
        HasDeltaTx = true,
        // Valori dell'IC-7300MK2 (il vecchio IC-7300 usa 10, 1A 07 e 1A 05 00 29).
        MemoryNameLength = 16,
        LastMemoryChannel = 101,
        AttenuatorValue = 0x20,
        IpPlusCommand = new byte[] { 0x16, 0x65 },
        TimeOutTimerCommand = new byte[] { 0x1A, 0x05, 0x00, 0x32 },
    };

    /// <summary>
    /// IC-7300 (prima versione): solo USB. Come la MK2, ma con questi
    /// valori propri: nomi di memoria di 10 caratteri (canali di 39 byte), IP+ 16 65 sostituito da 1A 07 e
    /// timer di trasmissione 1A 05 00 29.
    /// </summary>
    public static RadioProfile Ic7300Original()
    {
        var mk2 = Ic7300();
        return new RadioProfile
        {
            Id = "ic7300old",
            Name = "IC-7300",
            Subtitle = mk2.Subtitle,
            DefaultAddress = 0x94,
            Modes = mk2.Modes,
            Bands = mk2.Bands,
            Coverage = mk2.Coverage,
            MemoryGroups = mk2.MemoryGroups,
            HasLan = false,
            HasTuner = true,
            HasDeltaTx = true,
            MemoryNameLength = 10,
            LastMemoryChannel = 101,
            AttenuatorValue = 0x20,
            IpPlusCommand = new byte[] { 0x1A, 0x07 },
            TimeOutTimerCommand = new byte[] { 0x1A, 0x05, 0x00, 0x29 },
        };
    }

    public static RadioProfile For(Storage.DeviceKind kind) => kind switch
    {
        Storage.DeviceKind.Ic9700 => Ic9700(),
        Storage.DeviceKind.Ic7300Mk2 => Ic7300(),
        Storage.DeviceKind.Ic7300 => Ic7300Original(),
        Storage.DeviceKind.Ic705 => Ic705(),
        Storage.DeviceKind.Ic7760 => Ic7760(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, L.T("Non è una radio Icom.")),
    };

    /// <summary>
    /// IC-7760 (manuale CI-V Icom): indirizzo B2h, HF e 50 MHz, 200 W, doppio ricevitore (MAIN/SUB come l'IC-9700),
    /// controller e finale (RF deck) collegati fra loro. Il PC si collega alla presa USB B del controller. Memorie 01–99 più P1 e P2 (canali 100 e 101 come sull'IC-7300),
    /// con un solo blocco di frequenza e nomi di 10 caratteri (canale di 25 byte). L'accordatore è interno; l'attenuatore
    /// va a passi di 3 dB (18 dB).
    /// </summary>
    public static RadioProfile Ic7760()
    {
        var hf = Ic7300();
        return new RadioProfile
        {
            Id = "ic7760",
            Name = "IC-7760",
            Subtitle = "HF · 50 MHz · 200 W",
            DefaultAddress = 0xB2,
            // In rete il controller si comporta da server remoto Icom (RS-BA1): stesso protocollo delle altre Icom.
            HasLan = true,
            Modes = CommonModes,
            Bands = hf.Bands.Where(b => b.Name != "4").ToArray(),
            Coverage = new (long, long)[] { (30_000, 60_000_000) },
            MemoryGroups = new[] { new MemoryGroupDef(L.T("Memorie"), 0) },
            HasTuner = true,
            HasDeltaTx = true,
            HasDualReceiver = true,
            HasAudioPeakFilter = true,
            DeckSupply = true,
            MaximumWatts = 200,
            MemoryNameLength = 10,
            MemorySingleSide = true,
            FirstMemoryChannel = 1,
            LastMemoryChannel = 101,
            AttenuatorValue = 0x18,
            AttenuatorLabel = "18 dB",
            IpPlusCommand = new byte[] { 0x16, 0x65 },
            TimeOutTimerCommand = new byte[] { 0x1A, 0x05, 0x00, 0x56 },
        };
    }

    public static RadioProfile Ic9700() => new()
    {
        Id = "ic9700",
        Name = "IC-9700",
        Subtitle = "144 · 430 · 1200 MHz",
        DefaultAddress = 0xA2,
        Modes = CommonModes.Concat(new[] { new ModeDef("DV", 0x17), new ModeDef("DD", 0x22) }).ToArray(),
        Bands = new[]
        {
            new BandDef("144", 144_000_000, 146_000_000, 144_300_000, 0x01),
            new BandDef("430", 430_000_000, 440_000_000, 432_200_000, 0x01),
            new BandDef("1200", 1_240_000_000, 1_300_000_000, 1_296_200_000, 0x01),
        },
        Coverage = new (long, long)[] { (144_000_000, 148_000_000), (430_000_000, 450_000_000), (1_240_000_000, 1_300_000_000) },
        MemoryGroups = new[]
        {
            new MemoryGroupDef("144 MHz", 1), new MemoryGroupDef("430 MHz", 2), new MemoryGroupDef("1200 MHz", 3),
        },
        IsVhfUhf = true,
        HasDuplex = true,
        HasDtcs = true,
        HasDualReceiver = true,
        HasAfc = true,
        MemoryGroupBytes = 1,
        LongMemory = true,
        MemoryNameLength = 16,
        LastMemoryChannel = 99,
        AttenuatorValue = 0x10,
        IpPlusCommand = new byte[] { 0x16, 0x65 },
        TimeOutTimerCommand = new byte[] { 0x1A, 0x05, 0x00, 0x41 },
    };

    /// <summary>
    /// IC-705 (manuale CI-V Icom): indirizzo A4h, HF-50-70-144-430 MHz, 10 W, rete Wi-Fi. Niente IP+, APF e AFC
    /// da CI-V. Memorie in 100 gruppi di 100 canali più il gruppo 100 delle chiamate; canale di 111 byte.
    /// L'accordatore è esterno (AH-705).
    /// </summary>
    public static RadioProfile Ic705()
    {
        var hf = Ic7300();
        var groups = Enumerable.Range(0, 100).Select(g => new MemoryGroupDef(L.F($"Gruppo {g:00}"), g))
            .Append(new MemoryGroupDef(L.T("Canali di chiamata"), 100) { Labels = new[] { "144 C1", "144 C2", "430 C1", "430 C2" } })
            .ToArray();
        return new RadioProfile
        {
            Id = "ic705",
            Name = "IC-705",
            Subtitle = "HF · 50 · 70 · 144 · 430 MHz",
            DefaultAddress = 0xA4,
            Modes = CommonModes.Concat(new[] { new ModeDef("WFM", 0x06), new ModeDef("DV", 0x17) }).ToArray(),
            Bands = hf.Bands.Concat(new[]
            {
                new BandDef("144", 144_000_000, 146_000_000, 144_300_000, 0x01),
                new BandDef("430", 430_000_000, 440_000_000, 432_200_000, 0x01),
            }).ToArray(),
            Coverage = new (long, long)[] { (30_000, 199_999_999), (400_000_000, 470_000_000) },
            MemoryGroups = groups,
            HasTuner = true,
            HasDeltaTx = true,
            HasDuplex = true,
            HasDtcs = true,
            HasAudioPeakFilter = false,
            MaximumWatts = 10,
            PortableSupply = true,
            MemoryGroupBytes = 2,
            LongMemory = true,
            MemoryHasTransmitSide = true,
            MemoryNameLength = 16,
            FirstMemoryChannel = 0,
            LastMemoryChannel = 99,
            AttenuatorValue = 0x20,
            TimeOutTimerCommand = new byte[] { 0x1A, 0x05, 0x00, 0x43 },
        };
    }
}

public static class ToneTables
{
    public static readonly double[] Ctcss =
    {
        67.0, 69.3, 71.9, 74.4, 77.0, 79.7, 82.5, 85.4, 88.5, 91.5, 94.8, 97.4, 100.0, 103.5, 107.2, 110.9, 114.8,
        118.8, 123.0, 127.3, 131.8, 136.5, 141.3, 146.2, 151.4, 156.7, 159.8, 162.2, 165.5, 167.9, 171.3, 173.8,
        177.3, 179.9, 183.5, 186.2, 189.9, 192.8, 196.6, 199.5, 203.5, 206.5, 210.7, 218.1, 225.7, 229.1, 233.6,
        241.8, 250.3, 254.1,
    };

    public static readonly int[] Dtcs =
    {
        23, 25, 26, 31, 32, 36, 43, 47, 51, 53, 54, 65, 71, 72, 73, 74, 114, 115, 116, 122, 125, 131, 132, 134,
        143, 145, 152, 155, 156, 162, 165, 172, 174, 205, 212, 223, 225, 226, 243, 244, 245, 246, 251, 252, 255,
        261, 263, 265, 266, 271, 274, 306, 311, 315, 325, 331, 332, 343, 346, 351, 356, 364, 365, 371, 411, 412,
        413, 423, 431, 432, 445, 446, 452, 454, 455, 462, 464, 465, 466, 503, 506, 516, 523, 526, 532, 546, 565,
        606, 612, 624, 627, 631, 632, 654, 662, 664, 703, 712, 723, 731, 732, 734, 743, 754,
    };
}
