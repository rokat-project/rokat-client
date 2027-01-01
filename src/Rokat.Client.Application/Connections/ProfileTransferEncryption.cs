using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Rokat.Client.Application.Connections;

/// <summary>Encrypts the portable profile payload in authenticated, bounded AES-GCM chunks.</summary>
public static class ProfileTransferEncryption
{
    private static ReadOnlySpan<byte> Magic => "ROKATPT2"u8;
    private static ReadOnlySpan<byte> KeyInfo => "Rokat.ProfileTransferEncryption.v2"u8;
    private const int SaltSize = 16;
    private const int BindingSize = 32;
    private const int KeySize = 32;
    private const int TagSize = 16;
    private const int ChunkSize = 64 * 1024;
    private const int HeaderSize = 8 + SaltSize;
    public const long MaximumPayloadBytes = 1024L * 1024 * 1024;

    public const long MaximumEncryptedPayloadBytes = MaximumPayloadBytes +
                                                     ((MaximumPayloadBytes + ChunkSize - 1) / ChunkSize + 1) *
                                                     (TagSize + sizeof(int)) + HeaderSize;

    /// <summary>Creates an encrypting stream using a per-payload key derived from the profile key and random salt.</summary>
    public static Stream CreateEncryptingStream(Stream output, ReadOnlySpan<byte> transferKey,
        ReadOnlySpan<byte> binding)
    {
        ArgumentNullException.ThrowIfNull(output);
        ValidateInputs(transferKey, binding);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var header = new byte[HeaderSize];
        Magic.CopyTo(header);
        salt.CopyTo(header, Magic.Length);
        var key = DeriveKey(transferKey, salt);
        CryptographicOperations.ZeroMemory(salt);
        try
        {
            output.Write(header);
            return new ChunkedEncryptingStream(output, key, header, binding);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    /// <summary>Stages authenticated ciphertext and exposes the profile ZIP through a bounded plaintext stream.</summary>
    public static async Task<Stream> DecryptAsync(Stream input, long encryptedLength, string destination,
        ReadOnlyMemory<byte> transferKey, ReadOnlyMemory<byte> binding, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ValidateInputs(transferKey.Span, binding.Span);
        if (encryptedLength is < HeaderSize + sizeof(int) + TagSize or > MaximumEncryptedPayloadBytes)
            throw new InvalidDataException("The encrypted profile payload has an invalid size.");

        var staging = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.RandomAccess | FileOptions.DeleteOnClose);
        try
        {
            await CopyCiphertextAsync(input, staging, encryptedLength, token).ConfigureAwait(false);
            await staging.FlushAsync(token).ConfigureAwait(false);
            var blocks = await ValidateCiphertextAsync(staging, encryptedLength, transferKey, binding, token)
                .ConfigureAwait(false);
            staging.Position = 0;
            return new ChunkedDecryptingStream(staging, blocks, transferKey.Span, binding.Span);
        }
        catch
        {
            await staging.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task CopyCiphertextAsync(Stream input, FileStream staging, long length,
        CancellationToken token)
    {
        var buffer = new byte[81920];
        var remaining = length;
        try
        {
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token)
                    .ConfigureAwait(false);
                if (read == 0) throw new InvalidDataException("The encrypted profile payload is truncated.");
                await staging.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                remaining -= read;
            }

            if (await input.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new InvalidDataException("The encrypted profile payload contains trailing data.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static async Task<List<EncryptedBlock>> ValidateCiphertextAsync(FileStream source, long encryptedLength,
        ReadOnlyMemory<byte> transferKey, ReadOnlyMemory<byte> binding, CancellationToken token)
    {
        var header = new byte[HeaderSize];
        var lengthBytes = new byte[sizeof(int)];
        var ciphertext = new byte[ChunkSize];
        var plaintext = new byte[ChunkSize];
        var tag = new byte[TagSize];
        var nonce = new byte[12];
        var blocks = new List<EncryptedBlock>();
        byte[]? key = null;
        byte[]? associatedData = null;
        try
        {
            source.Position = 0;
            await source.ReadExactlyAsync(header, token).ConfigureAwait(false);
            if (!header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                throw new InvalidDataException("The encrypted profile payload has an invalid header.");

            key = DeriveKey(transferKey.Span, header.AsSpan(Magic.Length, SaltSize));
            using var cipher = new AesGcm(key, TagSize);
            associatedData = CreateAssociatedData(header, binding.Span);
            var remaining = encryptedLength - HeaderSize;
            long total = 0;
            uint sequence = 0;
            var shortChunkSeen = false;
            var terminalSeen = false;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                if (remaining < lengthBytes.Length + TagSize)
                    throw new InvalidDataException("The encrypted profile payload is truncated.");
                await source.ReadExactlyAsync(lengthBytes, token).ConfigureAwait(false);
                remaining -= lengthBytes.Length;
                var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
                if (length is < 0 or > ChunkSize || length > remaining - TagSize ||
                    total > MaximumPayloadBytes - length || (shortChunkSeen && length > 0))
                    throw new InvalidDataException("The encrypted profile payload has invalid chunk framing.");
                var blockOffset = source.Position;
                await source.ReadExactlyAsync(ciphertext.AsMemory(0, length), token).ConfigureAwait(false);
                remaining -= length;
                await source.ReadExactlyAsync(tag, token).ConfigureAwait(false);
                remaining -= TagSize;
                SetAssociatedData(associatedData, sequence, length);
                WriteNonce(nonce, sequence);
                try
                {
                    cipher.Decrypt(nonce, ciphertext.AsSpan(0, length), tag, plaintext.AsSpan(0, length),
                        associatedData);
                }
                catch (CryptographicException error)
                {
                    throw new InvalidDataException(
                        "The encrypted profile payload is damaged or belongs to another profile.", error);
                }

                CryptographicOperations.ZeroMemory(plaintext.AsSpan(0, length));
                if (length == 0)
                {
                    if (remaining != 0 || source.Position != encryptedLength)
                        throw new InvalidDataException("The encrypted profile payload contains trailing data.");
                    terminalSeen = true;
                    break;
                }

                blocks.Add(new EncryptedBlock(blockOffset, total, length, sequence));
                total += length;
                shortChunkSeen = length < ChunkSize;
                sequence = checked(sequence + 1);
            }

            return !terminalSeen
                ? throw new InvalidDataException("The encrypted profile payload has no terminal chunk.")
                : blocks;
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("The encrypted profile payload is truncated.", error);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (associatedData is not null) CryptographicOperations.ZeroMemory(associatedData);
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(ciphertext);
        }
    }

    private static byte[] CreateAssociatedData(ReadOnlySpan<byte> header, ReadOnlySpan<byte> binding)
    {
        var data = new byte[HeaderSize + BindingSize + sizeof(uint) + sizeof(int)];
        header.CopyTo(data);
        binding.CopyTo(data.AsSpan(HeaderSize));
        return data;
    }

    private static void SetAssociatedData(Span<byte> associatedData, uint sequence, int length)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(associatedData[(HeaderSize + BindingSize)..], sequence);
        BinaryPrimitives.WriteInt32LittleEndian(
            associatedData[(HeaderSize + BindingSize + sizeof(uint))..], length);
    }

    private static void ValidateInputs(ReadOnlySpan<byte> transferKey, ReadOnlySpan<byte> binding)
    {
        if (transferKey.Length != KeySize)
            throw new ArgumentException("The profile transfer key must contain 32 bytes.", nameof(transferKey));
        if (binding.Length != BindingSize)
            throw new ArgumentException("The profile binding must contain 32 bytes.", nameof(binding));
    }

    private static byte[] DeriveKey(ReadOnlySpan<byte> transferKey, ReadOnlySpan<byte> salt)
    {
        var key = new byte[KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, transferKey, key, salt, KeyInfo);
        return key;
    }

    private static void WriteNonce(Span<byte> nonce, uint sequence)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[8..], sequence);
    }

    private sealed record EncryptedBlock(long CiphertextOffset, long PlaintextOffset, int Length, uint Sequence);

    /// <summary>Reads plaintext on demand while retaining only an authenticated ciphertext staging file.</summary>
    private sealed class ChunkedDecryptingStream : Stream
    {
        private readonly FileStream _source;
        private readonly IReadOnlyList<EncryptedBlock> _blocks;
        private readonly byte[] _key;
        private readonly byte[] _header = new byte[HeaderSize];
        private readonly byte[] _associatedData;
        private readonly byte[] _ciphertext = new byte[ChunkSize];
        private readonly byte[] _plaintext = new byte[ChunkSize];
        private readonly byte[] _nonce = new byte[12];
        private readonly byte[] _lengthBytes = new byte[sizeof(int)];
        private readonly byte[] _tag = new byte[TagSize];
        private readonly AesGcm _cipher;
        private int _cachedBlock = -1;
        private int _position;
        private bool _disposed;

        public ChunkedDecryptingStream(FileStream source, IReadOnlyList<EncryptedBlock> blocks,
            ReadOnlySpan<byte> transferKey, ReadOnlySpan<byte> binding)
        {
            _source = source;
            _blocks = blocks;
            _source.Position = 0;
            _source.ReadExactly(_header);
            _key = DeriveKey(transferKey, _header.AsSpan(Magic.Length, SaltSize));
            _associatedData = CreateAssociatedData(_header, binding);
            _cipher = new AesGcm(_key, TagSize);
            Length = blocks.Count == 0 ? 0 : blocks[^1].PlaintextOffset + blocks[^1].Length;
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length { get; }

        public override long Position
        {
            get => _position;
            set
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (value < 0 || value > Length) throw new ArgumentOutOfRangeException(nameof(value));
                _position = checked((int)value);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (offset < 0 || count < 0 || offset > buffer.Length - count)
                throw new ArgumentOutOfRangeException(nameof(offset));
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var copied = 0;
            while (!buffer.IsEmpty && _position < Length)
            {
                var blockIndex = _position / ChunkSize;
                LoadBlock(blockIndex);
                var block = _blocks[blockIndex];
                var blockOffset = _position - checked((int)block.PlaintextOffset);
                var count = Math.Min(buffer.Length, block.Length - blockOffset);
                _plaintext.AsSpan(blockOffset, count).CopyTo(buffer);
                _position += count;
                copied += count;
                buffer = buffer[count..];
            }

            return copied;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        private void LoadBlock(int index)
        {
            if (_cachedBlock == index) return;
            _cachedBlock = -1;
            CryptographicOperations.ZeroMemory(_plaintext);
            var block = _blocks[index];
            _source.Position = block.CiphertextOffset - sizeof(int);
            _source.ReadExactly(_lengthBytes);
            if (BinaryPrimitives.ReadInt32LittleEndian(_lengthBytes) != block.Length)
                throw new InvalidDataException("The encrypted profile payload changed while it was being read.");
            _source.ReadExactly(_ciphertext.AsSpan(0, block.Length));
            _source.ReadExactly(_tag);
            SetAssociatedData(_associatedData, block.Sequence, block.Length);
            WriteNonce(_nonce, block.Sequence);
            try
            {
                _cipher.Decrypt(_nonce, _ciphertext.AsSpan(0, block.Length), _tag,
                    _plaintext.AsSpan(0, block.Length), _associatedData);
            }
            catch (CryptographicException error)
            {
                throw new InvalidDataException("The encrypted profile payload changed while it was being read.",
                    error);
            }

            CryptographicOperations.ZeroMemory(_ciphertext.AsSpan(0, block.Length));
            _cachedBlock = index;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0 || target > Length) throw new IOException("The plaintext stream position is invalid.");
            Position = target;
            return target;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;
            if (disposing)
            {
                _cipher.Dispose();
                CryptographicOperations.ZeroMemory(_key);
                CryptographicOperations.ZeroMemory(_plaintext);
                CryptographicOperations.ZeroMemory(_ciphertext);
                CryptographicOperations.ZeroMemory(_associatedData);
                CryptographicOperations.ZeroMemory(_header);
                CryptographicOperations.ZeroMemory(_tag);
                _source.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            _cipher.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            CryptographicOperations.ZeroMemory(_plaintext);
            CryptographicOperations.ZeroMemory(_ciphertext);
            CryptographicOperations.ZeroMemory(_associatedData);
            CryptographicOperations.ZeroMemory(_header);
            CryptographicOperations.ZeroMemory(_tag);
            await _source.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Buffers and authenticates bounded payload chunks without taking ownership of the ZIP entry stream.</summary>
    private sealed class ChunkedEncryptingStream : Stream
    {
        private readonly Stream _output;
        private readonly byte[] _key;
        private readonly byte[] _buffer = new byte[ChunkSize];
        private readonly byte[] _ciphertext = new byte[ChunkSize];
        private readonly byte[] _nonce = new byte[12];
        private readonly byte[] _associatedData = new byte[HeaderSize + BindingSize + sizeof(uint) + sizeof(int)];
        private readonly AesGcm _aes;
        private int _buffered;
        private uint _sequence;
        private bool _completed;
        private long _length;

        public ChunkedEncryptingStream(Stream output, byte[] key, byte[] header, ReadOnlySpan<byte> binding)
        {
            _output = output;
            _key = key;
            header.CopyTo(_associatedData, 0);
            binding.CopyTo(_associatedData.AsSpan(HeaderSize));
            _aes = new AesGcm(key, TagSize);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_completed;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_completed, this);
            if (buffer.Length > MaximumPayloadBytes - _length)
                throw new InvalidDataException("The profile payload exceeds the supported size.");
            _length += buffer.Length;
            while (!buffer.IsEmpty)
            {
                var count = Math.Min(ChunkSize - _buffered, buffer.Length);
                buffer[..count].CopyTo(_buffer.AsSpan(_buffered));
                _buffered += count;
                buffer = buffer[count..];
                if (_buffered == ChunkSize) WriteChunk(_buffer.AsSpan(0, _buffered));
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        private void Complete()
        {
            if (_completed) return;
            _completed = true;
            try
            {
                if (_buffered > 0) WriteChunk(_buffer.AsSpan(0, _buffered));
                WriteChunk(ReadOnlySpan<byte>.Empty);
            }
            finally
            {
                _aes.Dispose();
                CryptographicOperations.ZeroMemory(_key);
                CryptographicOperations.ZeroMemory(_buffer);
                CryptographicOperations.ZeroMemory(_ciphertext);
                CryptographicOperations.ZeroMemory(_associatedData);
            }
        }

        private void WriteChunk(ReadOnlySpan<byte> plaintext)
        {
            var ciphertext = _ciphertext.AsSpan(0, plaintext.Length);
            Span<byte> tag = stackalloc byte[TagSize];
            WriteNonce(_nonce, _sequence);
            BinaryPrimitives.WriteUInt32LittleEndian(_associatedData.AsSpan(HeaderSize + BindingSize), _sequence);
            BinaryPrimitives.WriteInt32LittleEndian(_associatedData.AsSpan(HeaderSize + BindingSize + sizeof(uint)),
                plaintext.Length);
            _aes.Encrypt(_nonce, plaintext, ciphertext, tag, _associatedData);
            Span<byte> lengthBytes = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, ciphertext.Length);
            _output.Write(lengthBytes);
            _output.Write(ciphertext);
            _output.Write(tag);
            if (_buffered > 0)
            {
                CryptographicOperations.ZeroMemory(_buffer.AsSpan(0, _buffered));
                _buffered = 0;
            }

            _sequence = checked(_sequence + 1);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Complete();
            base.Dispose(disposing);
        }

        public override void Flush() => _output.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _output.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
