namespace Ft8Decoder.Codec;

/// <summary>
/// Toni FT4 (lib/ft4/genft4.f90): 77 bit rimescolati con rvec, LDPC(174,91), mappa Gray a 4 toni e
/// quattro Costas 4x4. Trama: s4 d29 s4 d29 s4 d29 s4 = 103 simboli (piu' 2 di rampa nella forma d'onda).
/// </summary>
public static class Ft4Tones
{
    public const int NN = 103, ND = 87, NS = 16;

    internal static readonly int[] Icos4a = [0, 1, 3, 2];
    internal static readonly int[] Icos4b = [1, 0, 2, 3];
    internal static readonly int[] Icos4c = [2, 3, 1, 0];
    internal static readonly int[] Icos4d = [3, 2, 0, 1];
    internal static readonly int[] GrayMap = [0, 1, 3, 2];

    /// <summary>Sequenza che rende casuali i 77 bit (rvec di genft4 e ft4_decode).</summary>
    internal static readonly byte[] Rvec =
    [
        0, 1, 0, 0, 1, 0, 1, 0, 0, 1, 0, 1, 1, 1, 1, 0, 1, 0, 0, 0, 1, 0, 0, 1, 1, 0, 1, 1, 0,
        1, 0, 0, 1, 0, 1, 1, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 0, 0, 1, 1, 1, 1, 0, 0, 1, 0, 1,
        0, 1, 0, 1, 0, 1, 1, 0, 1, 1, 1, 1, 1, 0, 0, 0, 1, 0, 1,
    ];

    /// <summary>
    /// get_ft4_tones_from_77bits: 103 toni (0..3) dai 77 bit del messaggio (non ancora rimescolati).
    /// <paramref name="scrambled"/>, se dato, riceve i bit rimescolati (come msgbits di genft4).
    /// </summary>
    public static void FromMessageBits(ReadOnlySpan<byte> message77, Span<int> itone, Span<byte> scrambled = default)
    {
        Span<byte> m = stackalloc byte[77];
        for (int i = 0; i < 77; i++) m[i] = (byte)((message77[i] + Rvec[i]) % 2);
        if (!scrambled.IsEmpty) m.CopyTo(scrambled);
        Span<byte> cw = stackalloc byte[Ldpc174_91.N];
        Ldpc174_91.Encode(m, cw);
        Span<int> itmp = stackalloc int[ND];
        for (int i = 1; i <= ND; i++)
        {
            int s = cw[2 * i - 1] + 2 * cw[2 * i - 2];
            itmp[i - 1] = s <= 1 ? s : s == 2 ? 3 : 2;
        }
        Icos4a.CopyTo(itone);
        itmp[..29].CopyTo(itone[4..]);
        Icos4b.CopyTo(itone[33..]);
        itmp[29..58].CopyTo(itone[37..]);
        Icos4c.CopyTo(itone[66..]);
        itmp[58..87].CopyTo(itone[70..]);
        Icos4d.CopyTo(itone[99..]);
    }

    /// <summary>
    /// genft4(msg0, ichk=0, msgsent, msgbits, i4tone). Restituisce msgsent (37 caratteri);
    /// msgbits sono i bit gia' rimescolati, come in WSJT-X.
    /// </summary>
    internal static string GenFt4(MessagePacker77 packer, string msg0, Span<byte> msgbits, Span<int> itone, out int i3, out int n3)
    {
        string message = F.Fix(msg0, 37);
        int nul = message.IndexOf('\0');
        if (nul >= 0) message = F.Fix(message[..nul], 37);
        // toglie gli spazi iniziali con lo stesso ciclo di WSJT-X (message=message(i+1:))
        for (int i = 1; i <= 37; i++)
        {
            if (message[0] != ' ') break;
            message = F.Fix(i < 37 ? message[i..] : "", 37);
        }
        i3 = -1; n3 = -1;
        string c77 = packer.Pack77(message, ref i3, ref n3);
        string raw = packer.Unpack77(c77, 0, out bool ok);
        string msgsent = F.Fix(raw, 37);
        bool readOk = c77.Length >= 77;
        Span<byte> bits = stackalloc byte[77];
        for (int i = 0; i < 77 && readOk; i++)
        {
            char ch = c77[i];
            if (ch >= '0' && ch <= '9') bits[i] = (byte)(ch - '0');
            else if (ch == ' ') bits[i] = 0;
            else readOk = false;
        }
        if (readOk && ok)
        {
            FromMessageBits(bits, itone, msgbits);
            return msgsent;
        }
        msgbits[..77].Clear();
        itone[..NN].Clear();
        return F.Fix("*** bad message ***", 37);
    }
}
