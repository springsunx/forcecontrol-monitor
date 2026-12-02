using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Threading;

public sealed class RegisterPoint
{
    public int Function { get; set; }
    public int Address { get; set; }
    public string Format { get; set; }
    public string Order { get; set; }
    public double Scale { get; set; }
    public double Offset { get; set; }

    public RegisterPoint() { Order = "ABCD"; Scale = 1; }
    internal int Width { get { return Format == "u16" || Format == "i16" ? 1 : 2; } }

    internal bool IsValid()
    {
        return (Function == 3 || Function == 4) && Address >= 0 && Address <= 65536 - Width &&
            new[] { "u16", "i16", "u32", "i32", "f32" }.Contains(Format) &&
            new[] { "ABCD", "CDAB", "BADC", "DCBA" }.Contains(Order) &&
            (Width == 2 || Order == "ABCD") && Finite(Scale) && Finite(Offset);
    }

    internal double? Decode(byte[] bytes, int at)
    {
        uint data = 0;
        if (Width == 1) data = (uint)((bytes[at] << 8) | bytes[at + 1]);
        else for (var i = 0; i < 4; i++) data = data << 8 | bytes[at + Order.IndexOf((char)('A' + i))];
        double value;
        switch (Format)
        {
            case "f32": value = BitConverter.ToSingle(BitConverter.GetBytes(data), 0); break;
            case "i16": value = unchecked((short)data); break;
            case "i32": value = unchecked((int)data); break;
            default: value = data; break;
        }
        value = value * Scale + Offset;
        return Finite(value) ? (double?)value : null;
    }

    internal static bool Finite(double value) { return !double.IsNaN(value) && !double.IsInfinity(value); }
}

internal sealed class RtuReader : IDisposable
{
    private readonly SerialPort port;
    private readonly DirectConfig config;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private long readyAt;

    internal RtuReader(DirectConfig source)
    {
        config = source;
        port = new SerialPort(source.SerialPort, source.BaudRate, source.Parity == "E" ? Parity.Even :
            source.Parity == "O" ? Parity.Odd : Parity.None, 8, source.StopBits == 2 ? StopBits.Two : StopBits.One)
        {
            ReadTimeout = source.TimeoutMs, WriteTimeout = source.TimeoutMs, Handshake = Handshake.None,
            RtsEnable = source.RtsEnable, DtrEnable = source.DtrEnable
        };
        try
        {
            port.Open();
            if (source.InputSettleMs > 0) Thread.Sleep(source.InputSettleMs);
        }
        catch { port.Dispose(); throw; }
    }

    internal static ushort Crc(byte[] data, int count)
    {
        var result = 0xffff;
        for (var i = 0; i < count; i++)
        {
            result ^= data[i];
            for (var bit = 0; bit < 8; bit++) result = (result & 1) != 0 ? (result >> 1) ^ 0xa001 : result >> 1;
        }
        return (ushort)result;
    }

    internal static byte[] Request(int station, int function, int address, int count)
    {
        if (station < 1 || station > 247 || (function != 3 && function != 4) ||
            address < 0 || count < 1 || count > 125 || address > 65536 - count) throw new ArgumentException("Invalid read-only register request");
        var frame = new[] { (byte)station, (byte)function, (byte)(address >> 8), (byte)address,
            (byte)(count >> 8), (byte)count, (byte)0, (byte)0 };
        var crc = Crc(frame, 6);
        frame[6] = (byte)crc; frame[7] = (byte)(crc >> 8);
        return frame;
    }

    internal static byte[] Reply(byte[] frame, int station, int function, int count)
    {
        if (frame.Length < 5 || frame[0] != station || (frame[1] != function && frame[1] != (function | 0x80)))
            throw new IOException("Unexpected Modbus station or function");
        var crc = Crc(frame, frame.Length - 2);
        if (frame[frame.Length - 2] != (byte)crc || frame[frame.Length - 1] != (byte)(crc >> 8))
            throw new IOException("Invalid Modbus CRC");
        if ((frame[1] & 0x80) != 0) throw new IOException("Modbus exception " + frame[2]);
        if (frame[2] != count * 2 || frame.Length != 5 + count * 2) throw new IOException("Unexpected Modbus register count");
        var payload = new byte[count * 2];
        Array.Copy(frame, 3, payload, 0, payload.Length);
        return payload;
    }

    private void Read(byte[] buffer, int offset, int end, long deadline)
    {
        while (offset < end)
        {
            var remaining = deadline - clock.ElapsedMilliseconds;
            if (remaining <= 0) throw new TimeoutException("No complete reply from the Modbus slave");
            port.ReadTimeout = (int)remaining;
            offset += port.Read(buffer, offset, end - offset);
        }
    }

    private byte[] ReadBlock(int function, int address, int count)
    {
        var delay = readyAt - clock.ElapsedMilliseconds;
        if (delay > 0) Thread.Sleep((int)delay);
        try
        {
            port.DiscardInBuffer();
            var request = Request(config.Station, function, address, count);
            port.Write(request, 0, request.Length);
            var deadline = clock.ElapsedMilliseconds + config.TimeoutMs;
            var header = new byte[3];
            Read(header, 0, header.Length, deadline);
            if (header[0] != config.Station || (header[1] != function && header[1] != (function | 0x80)))
                throw new IOException("Unexpected Modbus header");
            if (header[1] == function && header[2] != count * 2) throw new IOException("Unexpected Modbus register count");
            var reply = new byte[(header[1] & 0x80) != 0 ? 5 : 5 + header[2]];
            Array.Copy(header, reply, header.Length);
            Read(reply, 3, reply.Length, deadline);
            return Reply(reply, config.Station, function, count);
        }
        finally
        {
            var bits = 9 + config.StopBits + (config.Parity == "N" ? 0 : 1);
            readyAt = clock.ElapsedMilliseconds + (long)Math.Ceiling(Math.Max(1.75, 3500.0 * bits / config.BaudRate));
        }
    }

    internal Dictionary<string, double?> Sample() { return Sample(config.Points, ReadBlock, config.MaximumRegisterGap); }

    internal static Dictionary<string, double?> Sample(IDictionary<string, RegisterPoint> points,
        Func<int,int,int,byte[]> read, int maximumGap = 0)
    {
        var list = points.OrderBy(entry => entry.Value.Function).ThenBy(entry => entry.Value.Address).ToArray();
        var result = new Dictionary<string, double?>();
        for (var i = 0; i < list.Length;)
        {
            var first = list[i].Value;
            var limit = first.Address + first.Width;
            var j = i + 1;
            for (; j < list.Length; j++)
            {
                var next = list[j].Value;
                if (next.Function != first.Function || next.Address - limit > maximumGap ||
                    next.Address + next.Width - first.Address > 125) break;
                limit = Math.Max(limit, next.Address + next.Width);
            }
            var data = read(first.Function, first.Address, limit - first.Address);
            for (; i < j; i++) result.Add(list[i].Key, list[i].Value.Decode(data, 2 * (list[i].Value.Address - first.Address)));
        }
        return result;
    }

    public void Dispose() { port.Dispose(); }
}
