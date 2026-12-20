namespace Ft8Decoder.Codec;

/// <summary>
/// Toni FST4/FST4W (lib/fst4/genfst4.f90): 160 simboli a 4 toni, cinque blocchi di sincronismo da 8
/// simboli e quattro blocchi di 30 simboli dati (codifica Gray di 2 bit della parola LDPC(240,*)).
/// FST4: 77 bit xor rvec + CRC24 -> LDPC(240,101). FST4W: 50 bit + CRC24 -> LDPC(240,74).
/// </summary>
public static class Fst4Tones
{
    public const int NN = 160, ND = 120, NS = 40;

    public static readonly int[] Sync1 = [0, 1, 3, 2, 1, 0, 2, 3];
    public static readonly int[] Sync2 = [2, 3, 1, 0, 3, 2, 0, 1];

    /// <summary>Vettore casuale sommato (mod 2) ai 77 bit del messaggio FST4.</summary>
    public static readonly byte[] Rvec =
    [
        0, 1, 0, 0, 1, 0, 1, 0, 0, 1, 0, 1, 1, 1, 1, 0, 1, 0, 0, 0, 1, 0, 0, 1, 1, 0, 1, 1, 0,
        1, 0, 0, 1, 0, 1, 1, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 0, 0, 1, 1, 1, 1, 0, 0, 1, 0, 1,
        0, 1, 0, 1, 0, 1, 1, 0, 1, 1, 1, 1, 1, 0, 0, 0, 1, 0, 1,
    ];

    /// <summary>
    /// Vero se l'ultimo pack77 di <see cref="GenFst4"/> non ha prodotto cifre binarie (genfst4 di
    /// WSJT-X si fermerebbe con un errore di lettura); qui i caratteri non binari valgono zero.
    /// </summary>
    [ThreadStatic] internal static bool LastC77NotBinary;

    /// <summary>
    /// genfst4(msg0, ichk, msgsent, msgbits, i4tone, iwspr). <paramref name="iwspr"/> in ingresso:
    /// 0 FST4, 1 FST4W (suggerimento i3=0 n3=6); in uscita 1 se il messaggio e' di tipo 0.6 (50 bit).
    /// Con messaggio non decodificabile i toni restano invariati e msgsent vale "*** bad message ***".
    /// </summary>
    public static string GenFst4(MessagePacker77 packer, string msg0, bool ichk, Span<byte> msgbits, Span<int> itone, ref int iwspr)
    {
        string message = F.Fix(msg0, 37);
        int nul = message.IndexOf('\0');
        if (nul >= 0) message = F.Fix(message[..nul], 37);
        for (int i = 1; i <= 37; i++)                    // stesso ciclo (difettoso) di WSJT-X
        {
            if (message[0] != ' ') break;
            message = F.Fix(i < message.Length ? message[i..] : "", 37);
        }
        int i3 = -1, n3 = -1;
        if (iwspr == 1) { i3 = 0; n3 = 6; }
        string c77 = packer.Pack77(message, ref i3, ref n3);
        string msgsent = F.Fix(packer.Unpack77(c77, 0, out bool ok), 37);
        LastC77NotBinary = c77.Length < 77 || c77.AsSpan(0, 77).ContainsAnyExcept('0', '1');
        msgbits[..101].Clear();
        iwspr = 0;
        if (i3 == 0 && n3 == 6)
        {
            iwspr = 1;
            for (int i = 0; i < 50; i++) msgbits[i] = (byte)(i < c77.Length && c77[i] == '1' ? 1 : 0);
            int ncrc = Crc24.Get(msgbits[..74]);
            for (int b = 0; b < 24; b++) msgbits[50 + b] = (byte)((ncrc >> (23 - b)) & 1);
        }
        else
        {
            for (int i = 0; i < 77; i++) msgbits[i] = (byte)(((i < c77.Length && c77[i] == '1' ? 1 : 0) + Rvec[i]) & 1);
            int ncrc = Crc24.Get(msgbits[..101]);
            for (int b = 0; b < 24; b++) msgbits[77 + b] = (byte)((ncrc >> (23 - b)) & 1);
        }
        if (ichk) return msgsent;
        if (!ok) { msgbits[..101].Clear(); return F.Fix("*** bad message ***", 37); }
        TonesFromBits(msgbits, itone, iwspr);
        return msgsent;
    }

    /// <summary>get_fst4_tones_from_bits: codifica LDPC, mappa Gray e blocchi di sincronismo.</summary>
    public static void TonesFromBits(ReadOnlySpan<byte> msgbits, Span<int> itone, int iwspr)
    {
        Span<byte> cw = stackalloc byte[240];
        if (iwspr == 0) Ldpc240Code.C101.Encode(msgbits[..101], cw);
        else Ldpc240Code.C74.Encode(msgbits[..74], cw);
        Span<int> itmp = stackalloc int[ND];
        for (int i = 1; i <= ND; i++)
        {
            int s = cw[2 * i - 1] + 2 * cw[2 * i - 2];
            itmp[i - 1] = s <= 1 ? s : s == 2 ? 3 : 2;
        }
        Sync1.CopyTo(itone[0..8]);
        itmp[0..30].CopyTo(itone[8..38]);
        Sync2.CopyTo(itone[38..46]);
        itmp[30..60].CopyTo(itone[46..76]);
        Sync1.CopyTo(itone[76..84]);
        itmp[60..90].CopyTo(itone[84..114]);
        Sync2.CopyTo(itone[114..122]);
        itmp[90..120].CopyTo(itone[122..152]);
        Sync1.CopyTo(itone[152..160]);
    }
}
