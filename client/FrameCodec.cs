using System;
using System.Text;

namespace StarshipDaemon.Client
{
    /// <summary>
    /// Builds request frames and parses response frames for the starship-daemon wire protocol.
    /// </summary>
    public static class FrameCodec
    {
        public const byte RequestPrompt = 1;
        public const byte RequestTimings = 2;
        public const byte RequestClear = 3;

        public const int HeaderLength = 5;
        public const int FixedBodyLength = 17;
        public const int MaxFrameLength = 65536;
        public const int MaxBodyLength = MaxFrameLength - HeaderLength;
        public const int MaxResponsePayloadLength = MaxBodyLength;
        public const int MaxCwdLength = 32768;
        public const int MaxKeymapLength = 256;
        public const int MaxConfigLength = 4096;

        /// <summary>
        /// Builds a request frame. Returns null when a field or the total frame exceeds protocol limits.
        /// </summary>
        public static byte[]? BuildRequest(
            byte kind,
            string cwd,
            int exitCode,
            string keymap,
            int width,
            string? config,
            bool disableCache)
        {
            if (kind != RequestPrompt && kind != RequestTimings && kind != RequestClear)
            {
                return null;
            }

            byte[] cwdBytes = Encoding.UTF8.GetBytes(cwd ?? string.Empty);
            if (cwdBytes.Length > MaxCwdLength)
            {
                return null;
            }

            byte[] keymapBytes = Encoding.UTF8.GetBytes(keymap ?? string.Empty);
            if (keymapBytes.Length > MaxKeymapLength)
            {
                return null;
            }

            byte[] configBytes = config == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(config);
            if (configBytes.Length > MaxConfigLength)
            {
                return null;
            }

            long bodyLength = FixedBodyLength + (long)cwdBytes.Length + keymapBytes.Length + configBytes.Length;
            if (bodyLength > MaxBodyLength)
            {
                return null;
            }

            byte[] frame = new byte[HeaderLength + (int)bodyLength];
            frame[0] = kind;
            WriteUInt32(frame, 1, (uint)bodyLength);

            int offset = HeaderLength;
            WriteUInt32(frame, offset, (uint)cwdBytes.Length);
            offset += 4;
            Buffer.BlockCopy(cwdBytes, 0, frame, offset, cwdBytes.Length);
            offset += cwdBytes.Length;

            WriteUInt32(frame, offset, unchecked((uint)exitCode));
            offset += 4;

            WriteUInt16(frame, offset, (ushort)keymapBytes.Length);
            offset += 2;
            Buffer.BlockCopy(keymapBytes, 0, frame, offset, keymapBytes.Length);
            offset += keymapBytes.Length;

            WriteUInt32(frame, offset, unchecked((uint)width));
            offset += 4;

            WriteUInt16(frame, offset, (ushort)configBytes.Length);
            offset += 2;
            Buffer.BlockCopy(configBytes, 0, frame, offset, configBytes.Length);
            offset += configBytes.Length;

            frame[offset] = disableCache ? (byte)1 : (byte)0;
            return frame;
        }

        /// <summary>
        /// Parses a complete response frame. Returns null for an invalid length or truncated payload.
        /// </summary>
        public static string? ParseResponse(byte[] buffer, int bytesRead)
        {
            if (buffer == null || bytesRead < 4 || bytesRead > buffer.Length)
            {
                return null;
            }

            uint payloadLength = (uint)(buffer[0]
                | (buffer[1] << 8)
                | (buffer[2] << 16)
                | (buffer[3] << 24));

            if (payloadLength == 0 || payloadLength > MaxResponsePayloadLength)
            {
                return null;
            }

            if (bytesRead != 4 + (int)payloadLength)
            {
                return null;
            }

            return Encoding.UTF8.GetString(buffer, 4, (int)payloadLength);
        }

        private static void WriteUInt16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
        }

        private static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }
    }
}
