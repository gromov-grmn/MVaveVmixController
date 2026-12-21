using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NAudio.Midi;

namespace MVaveVmixController.Services
{
    /// <summary>
    /// USB SysEx LED controller for M-VAVE SMC-PAD.
    /// Unlock sequence is replayed from an observed MidiSuite session.
    /// </summary>
    public sealed class MidiLedController : IDisposable
    {
        private readonly MidiOut _output;
        private readonly Action<string> _log;
        private readonly object _sendLock = new();
        private readonly Dictionary<int, (byte R, byte G, byte B)> _lastColors = new();
        private System.Threading.Timer? _keepAlive;
        private bool _sessionReady;
        private bool _disposed;

        // Captured MidiSuite connect/discovery + complete configuration-read sequence.
        // The final colour-write frame from the reference capture is deliberately omitted.
        private static readonly string[] UnlockFrames =
        {
            "F0 00 32 45 00 00 00 40 7F F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 40 02 00 00 00 00 10 7E 00 00 06 00 F7",
            "F0 00 32 0D 41 00 00 40 02 71 07 00 00 10 7E 00 00 12 00 F7",
            "F0 00 32 0D 41 00 00 40 02 62 0F 00 00 10 7E 00 00 1D 00 F7",
            "F0 00 32 0D 41 00 00 40 02 53 17 00 00 10 7E 00 00 28 00 F7",
            "F0 00 32 0D 41 00 00 40 02 44 1F 00 00 10 7E 00 00 33 00 F7",
            "F0 00 32 0D 41 00 00 40 02 35 27 00 00 10 7E 00 00 3E 00 F7",
            "F0 00 32 0D 41 00 00 40 02 26 2F 00 00 10 7E 00 00 49 00 F7",
            "F0 00 32 0D 41 00 00 40 02 17 37 00 00 10 7E 00 00 54 00 F7",
            "F0 00 32 0D 41 00 00 40 02 08 3F 00 00 10 7E 00 00 5F 00 F7",
            "F0 00 32 0D 41 00 00 40 02 79 46 00 00 10 7E 00 00 6A 00 F7",
            "F0 00 32 0D 41 00 00 40 02 6A 4E 00 00 10 7E 00 00 75 00 F7",
            "F0 00 32 0D 41 00 00 40 02 5B 56 00 00 10 7E 00 00 00 01 F7",
            "F0 00 32 0D 41 00 00 40 02 4C 5E 00 00 10 7E 00 00 0B 01 F7",
            "F0 00 32 0D 41 00 00 40 02 3D 66 00 00 10 7E 00 00 16 01 F7",
            "F0 00 32 0D 41 00 00 40 02 2E 6E 00 00 10 7E 00 00 21 01 F7",
            "F0 00 32 0D 41 00 00 40 02 1F 76 00 00 10 7E 00 00 2C 01 F7",
            "F0 00 32 0D 41 00 00 40 02 10 7E 00 00 10 7E 00 00 37 01 F7",
            "F0 00 32 0D 41 00 00 40 02 01 06 01 00 10 7E 00 00 42 01 F7",
            "F0 00 32 0D 41 00 00 40 02 72 0D 01 00 10 7E 00 00 4E 01 F7",
            "F0 00 32 0D 41 00 00 40 02 63 15 01 00 10 7E 00 00 59 01 F7",
            "F0 00 32 0D 41 00 00 40 02 54 1D 01 00 10 7E 00 00 64 01 F7",
            "F0 00 32 0D 41 00 00 40 02 45 25 01 00 10 7E 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 40 02 36 2D 01 00 10 7E 00 00 7A 01 F7",
            "F0 00 32 0D 41 00 00 40 02 27 35 01 00 10 7E 00 00 05 00 F7",
            "F0 00 32 0D 41 00 00 40 02 18 3D 01 00 10 7E 00 00 10 00 F7",
            "F0 00 32 0D 41 00 00 40 02 09 45 01 00 10 7E 00 00 1B 00 F7",
            "F0 00 32 0D 41 00 00 40 02 7A 4C 01 00 10 7E 00 00 26 00 F7",
            "F0 00 32 0D 41 00 00 40 02 6B 54 01 00 10 7E 00 00 31 00 F7",
            "F0 00 32 0D 41 00 00 40 02 5C 5C 01 00 40 07 00 00 74 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7",
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7"
        };

        private const string KeepAliveFrame =
            "F0 00 32 0D 41 00 00 00 02 00 00 00 00 40 01 00 00 6F 01 F7";

        public bool IsSessionReady => _sessionReady && !_disposed;

        public MidiLedController(MidiOut output, Action<string> log)
        {
            _output = output ?? throw new ArgumentNullException(nameof(output));
            _log = log ?? (_ => { });
        }

        public async Task StartSessionAsync()
        {
            ThrowIfDisposed();
            if (_sessionReady) return;

            _log("LED: запускаю процедуру MidiSuite (обнаружение + чтение конфигурации).");
            lock (_sendLock)
            {
                _lastColors.Clear();
            }

            int sent = 0;
            foreach (string frame in UnlockFrames)
            {
                SendHex(frame);
                sent++;
                await Task.Delay(40).ConfigureAwait(false);
            }

            // Give the controller time to process the final configuration request.
            await Task.Delay(200).ConfigureAwait(false);
            _sessionReady = true;

            SendKeepAlive();
            _keepAlive = new System.Threading.Timer(
                _ => SendKeepAlive(),
                null,
                TimeSpan.FromMilliseconds(500),
                TimeSpan.FromMilliseconds(500));

            _log($"LED: отправлено {sent} кадров и запущено поддержание сессии (500 мс).");
        }

        public void SetPadColor(int midiNote, byte red, byte green, byte blue)
        {
            ThrowIfDisposed();
            if (!_sessionReady) return;
            if (midiNote < 36 || midiNote > 67)
                throw new ArgumentOutOfRangeException(nameof(midiNote), "Поддерживаются Note 36–67.");

            var next = (red, green, blue);
            lock (_sendLock)
            {
                if (_lastColors.TryGetValue(midiNote, out var old) && old == next)
                    return;

                uint address = checked((uint)(0x345 + (midiNote - 36) * 26));
                byte[] data =
                {
                    0x05,
                    (byte)(address & 0xFF),
                    (byte)((address >> 8) & 0xFF),
                    (byte)((address >> 16) & 0xFF),
                    (byte)((address >> 24) & 0xFF),
                    0x03, 0x00, 0x00,
                    red, green, blue
                };

                byte checksum = (byte)(~data.Sum(b => b) & 0xFF);
                byte[] logical = new byte[6 + data.Length + 1];
                logical[0] = 0x00;
                logical[1] = 0x59;
                logical[2] = 0x22;
                logical[3] = (byte)data.Length;
                logical[4] = 0x00;
                logical[5] = 0x00;
                Array.Copy(data, 0, logical, 6, data.Length);
                logical[^1] = checksum;

                SendBuffer(EncodeUsbSysex(logical));
                _lastColors[midiNote] = next;
            }
        }

        public void SetAllPadsColor(IEnumerable<int> notes, byte red, byte green, byte blue)
        {
            foreach (int note in notes)
                SetPadColor(note, red, green, blue);
        }

        private void SendKeepAlive()
        {
            if (_disposed || !_sessionReady) return;
            try { SendHex(KeepAliveFrame); }
            catch (Exception ex) { _log("LED keep-alive error: " + ex.Message); }
        }

        private void SendHex(string hex)
        {
            byte[] bytes = hex.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => Convert.ToByte(x, 16)).ToArray();
            SendBuffer(bytes);
        }

        private void SendBuffer(byte[] bytes)
        {
            lock (_sendLock)
            {
                ThrowIfDisposed();
                _output.SendBuffer(bytes);
            }
        }

        private static byte[] EncodeUsbSysex(IReadOnlyList<byte> data)
        {
            var result = new List<byte> { 0xF0 };
            int accumulator = 0;
            int bitCount = 0;

            foreach (byte value in data)
            {
                accumulator |= value << bitCount;
                bitCount += 8;

                while (bitCount >= 7)
                {
                    result.Add((byte)(accumulator & 0x7F));
                    accumulator >>= 7;
                    bitCount -= 7;
                }
            }

            if (bitCount > 0)
                result.Add((byte)(accumulator & 0x7F));

            result.Add(0xF7);
            return result.ToArray();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MidiLedController));
        }

        public void Dispose()
        {
            lock (_sendLock)
            {
                if (_disposed) return;
                _disposed = true;
                _sessionReady = false;
                _keepAlive?.Dispose();
                _keepAlive = null;
            }
        }
    }
}
