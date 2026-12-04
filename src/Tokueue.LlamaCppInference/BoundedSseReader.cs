using System.Buffers;

namespace Tokueue.LlamaCppInference;

public sealed partial class LlamaCppClient
{
    private sealed class BoundedSseReader(Stream source, TimeSpan timeout)
    {
        private const int MaxEventBytes = 1024 * 1024;
        private readonly byte[] buffer = new byte[4096];
        private readonly ArrayBufferWriter<byte> line = new();
        private readonly ArrayBufferWriter<byte> data = new();
        private int consumed;
        private int length;
        private bool skipLineFeed;
        private bool firstLine = true;

        public async ValueTask<string?> ReadAsync(CancellationToken cancellationToken)
        {
            data.Clear();
            var hasData = false;
            while (await ReadLineAsync(cancellationToken))
            {
                var field = line.WrittenSpan;
                if (firstLine)
                {
                    firstLine = false;
                    if (field.StartsWith("\uFEFF"u8))
                    {
                        field = field[3..];
                    }
                }

                if (field.IsEmpty)
                {
                    if (hasData)
                    {
                        return StrictUtf8.GetString(data.WrittenSpan);
                    }
                    continue;
                }

                var delimiter = field.IndexOf((byte)':');
                var name = delimiter < 0 ? field : field[..delimiter];
                if (!name.SequenceEqual("data"u8))
                {
                    continue;
                }

                var value = delimiter < 0 ? [] : field[(delimiter + 1)..];
                if (!value.IsEmpty && value[0] == (byte)' ')
                {
                    value = value[1..];
                }
                var separator = hasData ? 1 : 0;
                if (value.Length > MaxEventBytes - data.WrittenCount - separator)
                {
                    throw new InvalidDataException();
                }

                if (hasData)
                {
                    data.Write("\n"u8);
                }
                data.Write(value);
                hasData = true;
            }

            // An event without its terminating blank line is discarded, including a partial DONE.
            return null;
        }

        private async ValueTask<bool> ReadLineAsync(CancellationToken cancellationToken)
        {
            line.Clear();
            while (true)
            {
                if (consumed == length)
                {
                    using var deadline = ReadDeadline(timeout, cancellationToken);
                    length = await source.ReadAsync(buffer, deadline.Token);
                    if (length == 0)
                    {
                        return false;
                    }
                    consumed = 0;
                }

                if (skipLineFeed)
                {
                    skipLineFeed = false;
                    if (buffer[consumed] == (byte)'\n')
                    {
                        consumed++;
                        continue;
                    }
                }

                var available = buffer.AsSpan(consumed, length - consumed);
                var newline = available.IndexOfAny((byte)'\r', (byte)'\n');
                var count = newline < 0 ? available.Length : newline;
                if (count > MaxEventBytes - line.WrittenCount)
                {
                    throw new InvalidDataException();
                }

                line.Write(available[..count]);
                consumed += count;
                if (newline >= 0)
                {
                    skipLineFeed = buffer[consumed++] == (byte)'\r';
                    return true;
                }
            }
        }
    }
}
