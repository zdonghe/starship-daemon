using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using StarshipDaemon.Client;

namespace StarshipDaemon.Client.Tests
{
    internal sealed class ReadReply
    {
        public byte[] Bytes { get; set; } = Array.Empty<byte>();

        public bool MessageComplete { get; set; } = true;

        public Exception? ReadException { get; set; }

        public Exception? CompleteException { get; set; }

        public TaskCompletionSource<int>? PendingRead { get; set; }

        public static ReadReply Frame(string payload, bool complete = true)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            byte[] frame = new byte[4 + bytes.Length];
            frame[0] = (byte)bytes.Length;
            frame[1] = (byte)(bytes.Length >> 8);
            frame[2] = (byte)(bytes.Length >> 16);
            frame[3] = (byte)(bytes.Length >> 24);
            Buffer.BlockCopy(bytes, 0, frame, 4, bytes.Length);
            return new ReadReply { Bytes = frame, MessageComplete = complete };
        }
    }

    internal sealed class ScriptedPipe : IPipeTransport
    {
        private readonly Queue<ReadReply> _replies;

        public ScriptedPipe(params ReadReply[] replies)
        {
            _replies = new Queue<ReadReply>(replies);
        }

        public List<byte[]> Writes { get; } = new List<byte[]>();

        public bool Disposed { get; private set; }

        public int DisposeCount { get; private set; }

        public Exception? WriteException { get; set; }

        public Exception? DisposeException { get; set; }

        public Exception? ReadCallException { get; set; }

        public ReadReply? LastReply { get; private set; }

        public void Write(byte[] buffer, int offset, int count)
        {
            byte[] copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            Writes.Add(copy);

            if (WriteException != null)
            {
                throw WriteException;
            }
        }

        public Task<int> ReadAsync(byte[] buffer, int offset, int count)
        {
            if (ReadCallException != null)
            {
                throw ReadCallException;
            }

            if (_replies.Count == 0)
            {
                throw new InvalidOperationException("Test pipe has no scripted response left.");
            }

            ReadReply reply = _replies.Dequeue();
            LastReply = reply;

            if (reply.ReadException != null)
            {
                return Task.FromException<int>(reply.ReadException);
            }

            if (reply.PendingRead != null)
            {
                return reply.PendingRead.Task;
            }

            Buffer.BlockCopy(reply.Bytes, 0, buffer, offset, reply.Bytes.Length);
            return Task.FromResult(reply.Bytes.Length);
        }

        public bool IsMessageComplete
        {
            get
            {
                if (LastReply?.CompleteException != null)
                {
                    throw LastReply.CompleteException;
                }

                return LastReply?.MessageComplete ?? true;
            }
        }

        public void Dispose()
        {
            DisposeCount++;
            Disposed = true;
            if (DisposeException != null)
            {
                throw DisposeException;
            }
        }
    }

    internal sealed class ScriptedTransportFactory : IPipeTransportFactory
    {
        private readonly Queue<Func<IPipeTransport>> _connectors;

        public ScriptedTransportFactory(params Func<IPipeTransport>[] connectors)
        {
            _connectors = new Queue<Func<IPipeTransport>>(connectors);
        }

        public int ConnectCount { get; private set; }

        public List<string> PipeNames { get; } = new List<string>();

        public List<int> Timeouts { get; } = new List<int>();

        public IPipeTransport Connect(string pipeName, int timeoutMilliseconds)
        {
            ConnectCount++;
            PipeNames.Add(pipeName);
            Timeouts.Add(timeoutMilliseconds);

            if (_connectors.Count == 0)
            {
                throw new InvalidOperationException("Test factory has no connector left.");
            }

            return _connectors.Dequeue()();
        }

        public static ScriptedTransportFactory Pipe(ScriptedPipe pipe)
        {
            return new ScriptedTransportFactory(() => pipe);
        }

        public static ScriptedTransportFactory Failure(Exception exception)
        {
            return new ScriptedTransportFactory(() => throw exception);
        }
    }

    internal static class FrameTestHelper
    {
        public static byte[] Frame(string payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            byte[] frame = new byte[4 + bytes.Length];
            BitConverter.GetBytes((uint)bytes.Length).CopyTo(frame, 0);
            Buffer.BlockCopy(bytes, 0, frame, 4, bytes.Length);
            return frame;
        }

        public static byte Kind(byte[] frame)
        {
            return frame[0];
        }

        public static string ReadConfig(byte[] frame)
        {
            int offset = 5;
            int cwdLength = BitConverter.ToInt32(frame, offset);
            offset += 4 + cwdLength;
            offset += 4;
            int keymapLength = BitConverter.ToUInt16(frame, offset);
            offset += 2 + keymapLength;
            offset += 4;
            int configLength = BitConverter.ToUInt16(frame, offset);
            offset += 2;
            return Encoding.UTF8.GetString(frame, offset, configLength);
        }

        public static bool ReadDisableCache(byte[] frame)
        {
            int offset = 5;
            int cwdLength = BitConverter.ToInt32(frame, offset);
            offset += 4 + cwdLength;
            offset += 4;
            int keymapLength = BitConverter.ToUInt16(frame, offset);
            offset += 2 + keymapLength;
            offset += 4;
            int configLength = BitConverter.ToUInt16(frame, offset);
            offset += 2 + configLength;
            return frame[offset] != 0;
        }

        public static int ReadWidth(byte[] frame)
        {
            int offset = 5;
            int cwdLength = BitConverter.ToInt32(frame, offset);
            offset += 4 + cwdLength;
            offset += 4;
            int keymapLength = BitConverter.ToUInt16(frame, offset);
            offset += 2 + keymapLength;
            return BitConverter.ToInt32(frame, offset);
        }
    }
}
