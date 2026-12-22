using System.IO;
using System.Text;
namespace MVaveVmixController;

internal sealed class Pocket(Action<byte[]> send)
{
    internal const int Size = 11724;
    internal static int Offset(int note) => note is >= 36 and <= 51 ?
        837 + (note - 36) * 26 : throw new ArgumentOutOfRangeException(nameof(note));

    internal static byte[] Encode(byte op, params byte[] data)
    {
        List<byte> result = [240];
        int bits = 0, count = 0;
        byte check = (byte)(255 - (data.Sum(x => (int)x) & 255));
        byte[] raw = [0, 89, op, (byte)data.Length, (byte)(data.Length >> 8), 0, .. data, check];
        foreach (byte b in raw)
        {
            bits |= b << count; count += 8;
            while (count >= 7) { result.Add((byte)(bits & 127)); bits >>= 7; count -= 7; }
        }
        if (count > 0) result.Add((byte)bits);
        result.Add(247);
        return result.ToArray();
    }
    internal static byte[] Decode(byte[] frame)
    {
        List<byte> raw = [];
        int bits = 0, count = 0;
        if (frame.Length < 10 || frame[0] != 240 || frame[^1] != 247) throw new InvalidDataException();
        foreach (byte b in frame[1..^1])
        {
            if (b > 127) throw new InvalidDataException();
            bits |= b << count; count += 7;
            if (count >= 8) { raw.Add((byte)bits); bits >>= 8; count -= 8; }
        }
        if (raw[0] != 0 || raw[1] != 89 || raw.Count != 7 + raw[3] + 256 * raw[4] + 65536 * raw[5] ||
           bits != 0 || count >= 7 || (raw.Skip(6).Sum(x => (int)x) & 255) != 255)
            throw new InvalidDataException("Ошибка формата или суммы SysEx");
        return raw.ToArray();
    }

    private readonly List<byte> frame = [];
    private TaskCompletionSource<byte[]>? pending;
    private byte expected;
    public void Receive(byte[] bytes)
    {
        foreach (byte b in bytes)
        {
            if (b >= 248) continue;
            if (b == 240) frame.Clear();
            if (frame.Count == 0 && b != 240) continue;
            frame.Add(b);
            if (frame.Count > 4096) { frame.Clear(); continue; }
            if (b != 247) continue;
            try
            {
                var raw = Decode(frame.ToArray());
                if (raw[2] == expected) pending?.TrySetResult(raw[6..^1]);
            }
            catch (InvalidDataException) { /* Ignore unrelated MIDI. */ }
            frame.Clear();
        }
    }
    public void Cancel() => pending?.TrySetCanceled();
    private async Task<byte[]> Exchange(byte op, params byte[] payload)
    {
        if (pending != null) throw new InvalidOperationException("SysEx занят");
        expected = op == 34 ? (byte)0 : op;
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            send(Encode(op, payload));
            return await pending.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { pending = null; }
    }
    private static byte[] Header(int offset, int length) => [5, .. BitConverter.GetBytes(offset), (byte)length, (byte)(length >> 8), 0];
    internal async Task Heartbeat()
    {
        byte[] header = [4, 0, 0, 0, 0, 8, 0, 0];
        var reply = await Exchange(35, header);
        if (reply.Length != 16 || !reply.Take(8).SequenceEqual(header))
            throw new InvalidDataException("Нет ответа Pocket");
    }
    internal string Model { get; private set; } = "";
    internal async Task<byte[]> Read()
    {
        string id = Encoding.ASCII.GetString(await Exchange(17)).Split('\0')[0];
        if (!id.StartsWith("SMC-PAD Pocket_", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Неизвестная модель " + id);
        Model = id;
        await Heartbeat(); byte[] buffer = new byte[Size];
        for (int i = 0; i < Size; i += 1009)
        {
            var n = Math.Min(1009, Size - i);
            var header = Header(i, n);
            var reply = await Exchange(35, header);
            if (reply.Length != 8 + n || !reply.Take(8).SequenceEqual(header))
                throw new InvalidDataException("Неверный блок " + i);
            Array.Copy(reply, 8, buffer, i, n);
        }
        for (int note = 36; note <= 51; note++)
        {
            int pos = Offset(note);
            if (buffer[pos - 3] != note || buffer[pos - 4] != 9 || buffer[pos - 5] != 0)
                throw new InvalidDataException("Раскладка отличается от канала 10, нот 36–51");
        }
        return buffer;
    }
    internal async Task Write(int note, int rgb)
    {
        var ack = await Exchange(34, [.. Header(Offset(note), 3), (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb]);
        if (ack.Length != 1 || ack[0] != 0) throw new IOException("Нет подтверждения записи RGB");
    }
}

