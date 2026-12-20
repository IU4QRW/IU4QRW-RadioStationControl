using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DualRigControl.Digital;

/// <summary>
/// I messaggi UDP di WSJT-X (schema 2): è così che Log4OM, GridTracker, JTAlert e altri programmi ricevono i QSO
/// registrati. Ogni QSO parte come «QSO registrato» (tipo 5) e «ADIF registrato» (tipo 12), come fa WSJT-X.
/// I campi sono interi e stringhe Qt in ordine di byte «big endian»; una stringa è la lunghezza (4 byte) e i byte UTF-8.
/// </summary>
public static class WsjtxUdp
{
    public const uint Magic = 0xADBCCBDA;
    public const uint Schema = 2;
    public const int QsoLoggedType = 5, LoggedAdifType = 12, HeartbeatType = 0;

    private static void U32(List<byte> data, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        data.AddRange(bytes.ToArray());
    }

    private static void U64(List<byte> data, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        data.AddRange(bytes.ToArray());
    }

    private static void Text(List<byte> data, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? "");
        U32(data, (uint)bytes.Length);
        data.AddRange(bytes);
    }

    /// <summary>Data e ora come le scrive Qt: giorno giuliano, millisecondi dalla mezzanotte e «UTC» (1).</summary>
    private static void DateTimeUtc(List<byte> data, DateTime utc)
    {
        utc = utc.ToUniversalTime();
        U64(data, (ulong)((utc.Date - DateTime.UnixEpoch.Date).Days + 2_440_588));
        U32(data, (uint)utc.TimeOfDay.TotalMilliseconds);
        data.Add(1);
    }

    private static List<byte> Header(int type, string id)
    {
        var data = new List<byte>();
        U32(data, Magic);
        U32(data, Schema);
        U32(data, (uint)type);
        Text(data, id);
        return data;
    }

    /// <summary>Tipo 12: la riga ADIF del QSO, con l'intestazione che WSJT-X mette davanti.</summary>
    public static byte[] LoggedAdif(string id, string adifRecord, string programId)
    {
        var data = Header(LoggedAdifType, id);
        Text(data, $"\n<adif_ver:5>3.1.0\n<programid:{Encoding.UTF8.GetByteCount(programId)}>{programId}\n<EOH>\n{adifRecord}");
        return data.ToArray();
    }

    /// <summary>Tipo 5: il QSO registrato, con i campi di WSJT-X 2.x.</summary>
    public static byte[] QsoLogged(string id, DateTime off, string dxCall, string dxGrid, ulong txFrequencyHz, string mode,
        string reportSent, string reportReceived, DateTime on, string myCall, string myGrid)
    {
        var data = Header(QsoLoggedType, id);
        DateTimeUtc(data, off);
        Text(data, dxCall);
        Text(data, dxGrid);
        U64(data, txFrequencyHz);
        Text(data, mode);
        Text(data, reportSent);
        Text(data, reportReceived);
        Text(data, "");         // potenza
        Text(data, "");         // commento
        Text(data, "");         // nome
        DateTimeUtc(data, on);
        Text(data, "");         // operatore
        Text(data, myCall);
        Text(data, myGrid);
        Text(data, "");         // scambio inviato
        Text(data, "");         // scambio ricevuto
        return data.ToArray();
    }

    /// <summary>Per le prove e per chi legge: tipo e testo del primo campo stringa dopo l'identificativo (solo tipo 12).</summary>
    public static (int Type, string Id, string? Adif)? Parse(byte[] packet)
    {
        if (packet.Length < 16 || BinaryPrimitives.ReadUInt32BigEndian(packet) != Magic) return null;
        var type = (int)BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8));
        var position = 12;
        string? Read()
        {
            if (position + 4 > packet.Length) return null;
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(position));
            position += 4;
            if (length < 0 || position + length > packet.Length) return null;
            var text = Encoding.UTF8.GetString(packet, position, length);
            position += length;
            return text;
        }
        var id = Read();
        if (id == null) return null;
        return (type, id, type == LoggedAdifType ? Read() : null);
    }

    /// <summary>Manda i messaggi a <paramref name="host"/>:<paramref name="port"/>. Falso se non si riesce (indirizzo non valido, rete assente).</summary>
    public static bool Send(string host, int port, params byte[][] packets)
    {
        try
        {
            using var client = new UdpClient();
            foreach (var packet in packets) client.Send(packet, packet.Length, host, port);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or ObjectDisposedException)
        {
            return false;
        }
    }
}
