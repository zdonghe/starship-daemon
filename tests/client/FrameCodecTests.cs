using System;
using System.Text;
using StarshipDaemon.Client;
using Xunit;

namespace StarshipDaemon.Client.Tests
{
    public sealed class FrameCodecTests
    {
        [Fact]
        public void BuildRequest_MatchesGoldenRustFrame()
        {
            byte[] expected =
            {
                0x02,
                0x15, 0x00, 0x00, 0x00,
                0x02, 0x00, 0x00, 0x00, 0x2F, 0x72,
                0xFD, 0xFF, 0xFF, 0xFF,
                0x02, 0x00, 0x76, 0x69,
                0x78, 0x00, 0x00, 0x00,
                0x00, 0x00,
                0x00,
            };

            byte[]? actual = FrameCodec.BuildRequest(
                FrameCodec.RequestTimings,
                "/r",
                -3,
                "vi",
                120,
                null,
                false);

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void BuildRequest_UsesRequestKinds()
        {
            Assert.Equal(1, FrameCodec.BuildRequest(1, "/repo", 0, "vi", 100, null, false)![0]);
            Assert.Equal(2, FrameCodec.BuildRequest(2, "/repo", 0, "vi", 100, null, false)![0]);
            Assert.Equal(3, FrameCodec.BuildRequest(3, ".", 0, string.Empty, 120, null, false)![0]);
            Assert.Null(FrameCodec.BuildRequest(0, "/repo", 0, "vi", 100, null, false));
            Assert.Null(FrameCodec.BuildRequest(4, "/repo", 0, "vi", 100, null, false));
        }

        [Fact]
        public void BuildRequest_EncodesUtf8ByteLengths()
        {
            const string cwd = "/repo/\u65E5\u672C\u8A9E";
            const string config = "C:\\cfg-\u00E9.toml";
            byte[] frame = FrameCodec.BuildRequest(1, cwd, 0, "emacs", 80, config, true)!;

            byte[] cwdBytes = Encoding.UTF8.GetBytes(cwd);
            byte[] keymapBytes = Encoding.UTF8.GetBytes("emacs");
            byte[] configBytes = Encoding.UTF8.GetBytes(config);
            int bodyLength = 17 + cwdBytes.Length + keymapBytes.Length + configBytes.Length;

            Assert.Equal(bodyLength, BitConverter.ToInt32(frame, 1));
            Assert.Equal(cwdBytes.Length, BitConverter.ToInt32(frame, 5));
            Assert.Equal(config, FrameTestHelper.ReadConfig(frame));
            Assert.Equal(80, FrameTestHelper.ReadWidth(frame));
            Assert.True(FrameTestHelper.ReadDisableCache(frame));
        }

        [Fact]
        public void BuildRequest_AcceptsFieldCapsInUtf8Bytes()
        {
            string cwd = new string('a', FrameCodec.MaxCwdLength);
            string keymap = new string('k', FrameCodec.MaxKeymapLength);
            string config = new string('c', FrameCodec.MaxConfigLength);

            byte[]? frame = FrameCodec.BuildRequest(1, cwd, 0, keymap, 120, config, false);

            Assert.NotNull(frame);
            Assert.Equal(5 + 17 + 32768 + 256 + 4096, frame!.Length);
            Assert.Equal(cwd, ReadCwd(frame));
            Assert.Equal(config, FrameTestHelper.ReadConfig(frame));
        }

        [Fact]
        public void BuildRequest_RejectsEachFieldOverCap()
        {
            Assert.Null(FrameCodec.BuildRequest(1, new string('a', 32769), 0, "vi", 120, null, false));
            Assert.Null(FrameCodec.BuildRequest(1, "/repo", 0, new string('k', 257), 120, null, false));
            Assert.Null(FrameCodec.BuildRequest(1, "/repo", 0, "vi", 120, new string('c', 4097), false));
        }

        [Fact]
        public void BuildRequest_ChecksCwdCapInBytesNotChars()
        {
            string atCap = new string('\u00E9', 16384);
            string overCap = new string('\u00E9', 16385);

            Assert.NotNull(FrameCodec.BuildRequest(1, atCap, 0, "vi", 120, null, false));
            Assert.Null(FrameCodec.BuildRequest(1, overCap, 0, "vi", 120, null, false));
        }

        [Fact]
        public void BuildRequest_NullConfigIsEmptyAndDoesNotChangeSize()
        {
            byte[] without = FrameCodec.BuildRequest(1, "/repo", 0, "vi", 120, null, false)!;
            byte[] empty = FrameCodec.BuildRequest(1, "/repo", 0, "vi", 120, string.Empty, false)!;

            Assert.Equal(without, empty);
            Assert.Equal(string.Empty, FrameTestHelper.ReadConfig(without));
        }

        [Fact]
        public void BuildRequest_DisableFlagAndSignedValues()
        {
            byte[] frame = FrameCodec.BuildRequest(1, "/repo", -3, "vi", unchecked((int)0xFFFFFFFE), null, true)!;

            Assert.Equal(-3, BitConverter.ToInt32(frame, 5 + 4 + 5));
            Assert.True(FrameTestHelper.ReadDisableCache(frame));
        }

        [Fact]
        public void ParseResponse_RoundTripsPayload()
        {
            byte[] response = FrameTestHelper.Frame("prompt>");

            Assert.Equal("prompt>", FrameCodec.ParseResponse(response, response.Length));
        }

        [Fact]
        public void ParseResponse_RoundTripsUnicodeAndMaximumPayload()
        {
            const string unicode = "\u65E5\u672C\u8A9E prompt";
            byte[] unicodeFrame = FrameTestHelper.Frame(unicode);
            Assert.Equal(unicode, FrameCodec.ParseResponse(unicodeFrame, unicodeFrame.Length));

            int max = FrameCodec.MaxResponsePayloadLength;
            byte[] buffer = new byte[4 + max];
            BitConverter.GetBytes((uint)max).CopyTo(buffer, 0);
            for (int index = 4; index < buffer.Length; index++)
            {
                buffer[index] = (byte)'a';
            }

            string? parsed = FrameCodec.ParseResponse(buffer, buffer.Length);
            Assert.NotNull(parsed);
            Assert.Equal(max, parsed!.Length);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void ParseResponse_RejectsShortReads(int bytesRead)
        {
            byte[] buffer = new byte[8];
            Assert.Null(FrameCodec.ParseResponse(buffer, bytesRead));
        }

        [Fact]
        public void ParseResponse_RejectsZeroLengthAndOversizedLength()
        {
            byte[] zero = new byte[4];
            Assert.Null(FrameCodec.ParseResponse(zero, zero.Length));

            byte[] oversized = new byte[65536];
            BitConverter.GetBytes((uint)FrameCodec.MaxResponsePayloadLength + 1).CopyTo(oversized, 0);
            Assert.Null(FrameCodec.ParseResponse(oversized, oversized.Length));
        }

        [Fact]
        public void ParseResponse_RejectsTruncatedAndExtraBytes()
        {
            byte[] response = FrameTestHelper.Frame("hello");

            Assert.Null(FrameCodec.ParseResponse(response, response.Length - 1));

            byte[] padded = new byte[response.Length + 1];
            response.CopyTo(padded, 0);
            Assert.Null(FrameCodec.ParseResponse(padded, padded.Length));
            Assert.Null(FrameCodec.ParseResponse(response, response.Length + 1));
            Assert.Null(FrameCodec.ParseResponse(null!, 5));
        }

        private static string ReadCwd(byte[] frame)
        {
            int length = BitConverter.ToInt32(frame, 5);
            return Encoding.UTF8.GetString(frame, 9, length);
        }
    }
}
