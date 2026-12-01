using System.Text.RegularExpressions;

namespace DualRigControl.Remote;

/// <summary>Un utente che può collegarsi alla stazione, con il suo livello di accesso.</summary>
public sealed record StationAccount(string Name, string Password, bool FullAccess);

/// <summary>Che cosa può fare un collegamento su un apparato in questo momento.</summary>
public enum StationRole
{
    /// <summary>Ascolta e guarda: non comanda nulla.</summary>
    Listener,
    /// <summary>Utente in sola ricezione, quando nessun operatore usa la radio: può solo sintonizzare.</summary>
    Tuner,
    /// <summary>Utente con accesso completo che ha il comando dell'apparato.</summary>
    Operator,
}

/// <summary>
/// Che cosa è permesso a chi non ha il comando completo. Sono elenchi di ciò che è <b>consentito</b>: tutto il
/// resto (trasmissione, memorie, menu, accensione, antenna, rotore) è rifiutato dalla stazione.
/// </summary>
public static class StationAccessRules
{
    /// <summary>Una richiesta CI-V che legge soltanto (il messaggio senza indirizzi).</summary>
    public static bool IsCivRead(byte[] b) => b switch
    {
        [0x03] or [0x04] or [0x0C] or [0x0F] or [0x11] or [0x12] => true,
        // IC-9700: quale ricevitore (principale o secondario) è scelto.
        [0x07, 0xD2] => true,
        [0x15, _] or [0x14, _] or [0x16, _] or [0x1B, _] or [0x21, _] or [0x25, _] or [0x26, _] => true,
        // 1A 07 è l'IP+ della IC-7300.
        [0x19, 0x00] or [0x1C, 0x00] or [0x1C, 0x01] or [0x1A, 0x03] or [0x1A, 0x04] or [0x1A, 0x06] or [0x1A, 0x07] => true,
        [0x1A, 0x05, _, _] => true,
        [0x27, 0x10] or [0x27, 0x11] or [0x27, 0x12] or [0x27, 0x13] => true,
        [0x27, >= 0x14 and <= 0x1F, _] => true,
        _ => false,
    };

    /// <summary>Un comando CI-V che cambia solo la ricezione.</summary>
    public static bool IsCivTuning(byte[] b) => b switch
    {
        [0x00, ..] or [0x05, ..] or [0x01, ..] or [0x06, ..] or [0x07, ..] => true,
        [0x25, _, _, ..] or [0x26, _, _, ..] => true,
        [0x1A, 0x03 or 0x04 or 0x06 or 0x07, _, ..] or [0x11, _] => true,
        // Volume, guadagno RF, squelch, PBT e notch: mai potenza, microfono, compressore o VOX.
        [0x14, 0x01 or 0x02 or 0x03 or 0x07 or 0x08 or 0x0D or 0x12, _, ..] => true,
        // Preamplificatore, AGC, NB, NR, notch: mai VOX, break-in o compressore.
        [0x16, 0x02 or 0x12 or 0x22 or 0x40 or 0x41 or 0x48 or 0x57 or 0x65, _] => true,
        [0x21, 0x00 or 0x01, _, ..] => true,
        [0x27, >= 0x14 and <= 0x1F, _, _, ..] => true,
        _ => false,
    };

    /// <summary>Accende i dati dello scope: a chi non comanda si risponde «va bene» senza toccare la radio.</summary>
    public static bool IsScopeSwitch(byte[] b) => b is [0x27, >= 0x10 and <= 0x13, _];

    private static readonly Regex FtTuning = new(
        @"^(F[AB]\d{9}|MD0[1-9A-E]|BS\d\d|SV|AB|BA|VM|CH[01]|MC\d{3}|AG0\d{3}|RG0\d{3}|SQ0\d{3}|GT0[0-4]|PA0[0-2]|RA0[01]|" +
        @"NA0[01]|SH0\d{2,3}|IS0[+-]\d{4}|NB0[01]|NL0\d{3}|NR0[01]|RL0\d{2}|BC0[01]|BP0\d{4}|CO0\d{5}|RT[01]|RC|RU\d{4}|RD\d{4});$",
        RegexOptions.CultureInvariant);

    /// <summary>Un comando CAT della FT-991A che cambia solo la ricezione.</summary>
    public static bool IsFt991Tuning(string command) => command.Length <= 16 && FtTuning.IsMatch(command);
}
