using System.Buffers.Binary;
using System.Text;

namespace DualRigControl.Net;

/// <summary>
/// Pacchetti del protocollo di rete Icom (quello usato da RS-BA1): tre flussi UDP (controllo, CI-V, audio).
/// La struttura viene dalla documentazione pubblica dei progetti che l'hanno studiato e
/// NON è ancora stata provata con una radio vera.
/// </summary>
public static class IcomPackets
{
    public const int DefaultControlPort = 50001;
    public const int SampleRate = 48000;
    /// <summary>20 ms di audio mono a 16 bit.</summary>
    public const int AudioFrameBytes = SampleRate / 50 * 2;
    /// <summary>Un blocco di 20 ms viaggia in due pacchetti: 1364 + 556 byte.</summary>
    public const int AudioChunkBytes = 1364;

    public const ushort TypeData = 0x00;
    public const ushort TypeRetransmit = 0x01;
    public const ushort TypeAreYouThere = 0x03;
    public const ushort TypeIAmHere = 0x04;
    public const ushort TypeDisconnect = 0x05;
    public const ushort TypeReady = 0x06;
    public const ushort TypePing = 0x07;

    public const int PingLength = 0x15;
    public const int LoginLength = 0x80;
    public const int LoginReplyLength = 0x60;
    public const int TokenLength = 0x40;
    public const int CapabilitiesLength = 0xA8;
    public const int StreamLength = 0x90;
    public const int StatusLength = 0x50;

    // Tabella di sostituzione per utente e password (caratteri da spazio a ~).
    private static readonly byte[] Substitution =
    {
        0x47, 0x5d, 0x4c, 0x42, 0x66, 0x20, 0x23, 0x46, 0x4e, 0x57, 0x45, 0x3d, 0x67, 0x76, 0x60, 0x41, 0x62, 0x39, 0x59, 0x2d, 0x68, 0x7e,
        0x7c, 0x65, 0x7d, 0x49, 0x29, 0x72, 0x73, 0x78, 0x21, 0x6e, 0x5a, 0x5e, 0x4a, 0x3e, 0x71, 0x2c, 0x2a, 0x54, 0x3c, 0x3a, 0x63, 0x4f,
        0x43, 0x75, 0x27, 0x79, 0x5b, 0x35, 0x70, 0x48, 0x6b, 0x56, 0x6f, 0x34, 0x32, 0x6c, 0x30, 0x61, 0x6d, 0x7b, 0x2f, 0x4b, 0x64, 0x38,
        0x2b, 0x2e, 0x50, 0x40, 0x3f, 0x55, 0x33, 0x37, 0x25, 0x77, 0x24, 0x26, 0x74, 0x6a, 0x28, 0x53, 0x4d, 0x69, 0x22, 0x5c, 0x44, 0x31,
        0x36, 0x58, 0x3b, 0x7a, 0x51, 0x5f, 0x52,
    };

    public static ReadOnlySpan<byte> SubstitutionTable => Substitution;

    /// <summary>Utente o password nel formato richiesto dalla radio (16 byte). È un offuscamento, non una cifratura.</summary>
    public static byte[] Passcode(string text)
    {
        var result = new byte[16];
        for (var i = 0; i < (text?.Length ?? 0) && i < result.Length; i++)
        {
            var code = text![i] + i;
            if (code > 126) code = 32 + code % 127;
            result[i] = code is >= 32 and <= 126 ? Substitution[code - 32] : (byte)0;
        }
        return result;
    }

    /// <summary>Intestazione comune: lunghezza, tipo, sequenza, identificativo locale e remoto.</summary>
    public static byte[] Header(int length, ushort type, uint local, uint remote, ushort sequence = 0)
    {
        var packet = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, (uint)length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), type);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), local);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), remote);
        return packet;
    }

    public static ushort Type(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
    public static ushort Sequence(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt16LittleEndian(packet[6..]);
    public static uint Sender(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);

    public static bool IsValid(ReadOnlySpan<byte> packet) =>
        packet.Length >= 16 && BinaryPrimitives.ReadUInt32LittleEndian(packet) == packet.Length;

    // ---------- Flusso di controllo ----------

    private static void ControlPreamble(byte[] packet, byte requestReply, byte requestType, ushort inner)
    {
        packet[0x13] = (byte)(packet.Length - 0x10);
        packet[0x14] = requestReply;
        packet[0x15] = requestType;
        packet[0x17] = (byte)inner;
        packet[0x18] = (byte)(inner >> 8);
    }

    public static byte[] Login(uint local, uint remote, ushort inner, ushort tokenRequest, string user, string password, string computer)
    {
        var packet = Header(LoginLength, TypeData, local, remote);
        ControlPreamble(packet, 0x01, 0x00, inner);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x1A), tokenRequest);
        Passcode(user).CopyTo(packet, 0x40);
        Passcode(password).CopyTo(packet, 0x50);
        Encoding.ASCII.GetBytes(computer.Length > 15 ? computer[..15] : computer).CopyTo(packet, 0x60);
        return packet;
    }

    /// <summary>magic: 0x02 primo rinnovo, 0x05 rinnovo periodico, 0x01 chiusura.</summary>
    public static byte[] Token(uint local, uint remote, ushort inner, byte magic, ReadOnlySpan<byte> authId)
    {
        var packet = Header(TokenLength, TypeData, local, remote);
        ControlPreamble(packet, 0x01, magic, inner);
        authId.CopyTo(packet.AsSpan(0x1A));
        return packet;
    }

    /// <summary>Richiesta dei flussi CI-V e audio (48 kHz, 16 bit, mono, nei due sensi).</summary>
    public static byte[] StreamRequest(uint local, uint remote, ushort inner, ReadOnlySpan<byte> authId, ReadOnlySpan<byte> radioId,
        ReadOnlySpan<byte> radioName, string user, int localCivPort, int localAudioPort, int transmitBufferMs)
    {
        var packet = Header(StreamLength, TypeData, local, remote);
        ControlPreamble(packet, 0x01, 0x03, inner);
        authId.CopyTo(packet.AsSpan(0x1A));
        radioId.CopyTo(packet.AsSpan(0x20));
        // Il nome va rimandato esattamente come l'ha dichiarato la radio (32 byte).
        radioName[..Math.Min(32, radioName.Length)].CopyTo(packet.AsSpan(0x40));
        Passcode(user).CopyTo(packet, 0x60);
        packet[0x70] = 0x01; // audio in ricezione
        packet[0x71] = 0x01; // audio in trasmissione
        packet[0x72] = 0x04; // PCM lineare 16 bit mono
        packet[0x73] = 0x04;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0x74), SampleRate);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0x78), SampleRate);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0x7C), (uint)localCivPort);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0x80), (uint)localAudioPort);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0x84), (uint)transmitBufferMs);
        packet[0x88] = 0x01;
        return packet;
    }

    // ---------- Flusso CI-V ----------

    public static byte[] CivOpenClose(uint local, uint remote, ushort civSequence, bool open)
    {
        var packet = Header(0x16, TypeData, local, remote);
        packet[0x10] = 0xC0;
        packet[0x11] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0x13), civSequence);
        packet[0x15] = (byte)(open ? 0x05 : 0x00);
        return packet;
    }

    public static byte[] CivData(uint local, uint remote, ushort civSequence, ReadOnlySpan<byte> data)
    {
        var packet = Header(0x15 + data.Length, TypeData, local, remote);
        packet[0x10] = 0xC1;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0x11), (ushort)data.Length);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0x13), civSequence);
        data.CopyTo(packet.AsSpan(0x15));
        return packet;
    }

    public static byte[]? CivPayload(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 0x16 || Type(packet) != TypeData || packet[0x10] != 0xC1) return null;
        var length = BinaryPrimitives.ReadUInt16LittleEndian(packet[0x11..]);
        return 0x15 + length == packet.Length ? packet.Slice(0x15, length).ToArray() : null;
    }

    // ---------- Flusso audio ----------

    public static byte[] Audio(uint local, uint remote, ushort audioSequence, ReadOnlySpan<byte> pcm)
    {
        var packet = Header(0x18 + pcm.Length, TypeData, local, remote);
        packet[0x10] = 0x80;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0x12), audioSequence);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0x16), (ushort)pcm.Length);
        pcm.CopyTo(packet.AsSpan(0x18));
        return packet;
    }

    public static byte[]? AudioPayload(ReadOnlySpan<byte> packet)
    {
        if (packet.Length <= 0x18 || Type(packet) != TypeData) return null;
        var length = BinaryPrimitives.ReadUInt16BigEndian(packet[0x16..]);
        return 0x18 + length == packet.Length ? packet[0x18..].ToArray() : null;
    }
}
