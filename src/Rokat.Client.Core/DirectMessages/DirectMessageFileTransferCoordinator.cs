using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rokat.Client.Core.Files;

namespace Rokat.Client.Core.DirectMessages;

/// <summary>Streams encrypted direct-file frames over an authorized reliable DataChannel and commits received files atomically.</summary>
public static class DirectMessageFileTransferCoordinator
{
    private const uint FrameMagic = 0x52444D46;
    private const byte ProtocolVersion = 1;
    private const byte DataFrame = 1;
    private const byte FinalFrame = 2;
    private const byte ReceiptFrame = 3;
    private const byte SkipFrame = 4;
    private const int HeaderBytes = 42;
    private const int AuthenticationTagBytes = 16;
    private const int ChunkBytes = 60 * 1024;
    private static readonly TimeSpan InactivityTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FinalizationTimeout = TimeSpan.FromMinutes(30);
    private const int MaximumPlaintextFrameBytes = DirectMessageDataChannelSession.MaxFrameBytes - HeaderBytes - AuthenticationTagBytes;

    /// <summary>Creates a fresh 256-bit transfer key to place in the authenticated Olm signaling envelope.</summary>
    public static byte[] CreateTransferKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>Pins the offered file for reading from offer creation through transfer completion.</summary>
    public static FileStream OpenSource(string sourcePath) =>
        new(sourcePath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = ChunkBytes,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });

    /// <summary>Streams one item and returns true only after verifying its receipt. A negotiated skip returns false.</summary>
    public static async Task<bool> SendItemAsync(
        IDirectFileChannel session, Guid transferId, FileStream source, long fileSize,
        ReadOnlyMemory<byte> transferKey, bool senderIsInitiator, IProgress<long>? progress,
        Func<bool>? skipRequested, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(source);
        ValidateTransfer(transferId, fileSize, transferKey.Span);
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Position != 0 || source.Length != fileSize)
            throw new IOException("The source file no longer matches the offer.");

        var sendKey = DeriveKey(transferKey.Span, transferId,
            senderIsInitiator ? "initiator-to-recipient" : "recipient-to-initiator");
        var receiveKey = DeriveKey(transferKey.Span, transferId,
            senderIsInitiator ? "recipient-to-initiator" : "initiator-to-recipient");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(InactivityTimeout);
            var operationToken = deadline.Token;
            using var encryptor = new AesGcm(sendKey, AuthenticationTagBytes);
            using var decryptor = new AesGcm(receiveKey, AuthenticationTagBytes);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
            var frameBuffer = ArrayPool<byte>.Shared.Rent(ChunkBytes + HeaderBytes + AuthenticationTagBytes);
            byte[]? digest = null;
            try
            {
                long transferred = 0;
                ulong index = 0;
                while (transferred < fileSize && skipRequested?.Invoke() != true)
                {
                    operationToken.ThrowIfCancellationRequested();
                    var requested = (int)Math.Min(ChunkBytes, fileSize - transferred);
                    var read = await source.ReadAsync(buffer.AsMemory(0, requested), operationToken).ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException("The source file ended before its declared size.");
                    hash.AppendData(buffer, 0, read);
                    var frameLength = EncryptFrame(encryptor, transferId, fileSize, index, DataFrame,
                        buffer.AsSpan(0, read), frameBuffer);
                    await session.SendMessageAsync(frameBuffer.AsMemory(0, frameLength), operationToken).ConfigureAwait(false);
                    deadline.CancelAfter(InactivityTimeout);
                    transferred = checked(transferred + read);
                    index = checked(index + 1);
                    if (transferred < fileSize) progress?.Report(transferred);
                }

                var skip = skipRequested?.Invoke() == true;
                if (!skip && (transferred != fileSize || source.Length != fileSize))
                    throw new IOException("The source file size changed during transfer.");
                digest = skip ? [] : hash.GetHashAndReset();
                var finalFrameLength = EncryptFrame(encryptor, transferId, fileSize, index, skip ? SkipFrame : FinalFrame,
                    digest, frameBuffer);
                await session.SendMessageAsync(frameBuffer.AsMemory(0, finalFrameLength), operationToken).ConfigureAwait(false);
                BeginFinalization(deadline, skip ? null : progress, fileSize);
                var completed = await WaitForReceiptAsync(session, decryptor, transferId, fileSize, index, digest,
                    skipRequested is not null, operationToken).ConfigureAwait(false);
                if (completed) progress?.Report(fileSize);
                return completed;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("The direct-file transfer made no progress before its inactivity timeout.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
                CryptographicOperations.ZeroMemory(frameBuffer);
                if (digest is not null) CryptographicOperations.ZeroMemory(digest);
                ArrayPool<byte>.Shared.Return(buffer);
                ArrayPool<byte>.Shared.Return(frameBuffer);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sendKey);
            CryptographicOperations.ZeroMemory(receiveKey);
        }
    }

    /// <summary>Commits a saved path after the move, or a skip after its receipt, before waiting for channel close.</summary>
    public static async Task<string?> ReceiveItemAsync(
        IDirectFileChannel session, Guid transferId, string fileName, long fileSize, string destinationDirectory,
        ReadOnlyMemory<byte> transferKey, bool senderIsInitiator, IProgress<long>? progress,
        Action<string?>? onCommitted, Func<bool>? skipRequested, bool lastItem, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ValidateTransfer(transferId, fileSize, transferKey.Span);
        var safeName = ValidateFileName(fileName);
        var directory = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".rokat-transfer-{Guid.NewGuid():N}.tmp");
        var receiveKey = DeriveKey(transferKey.Span, transferId,
            senderIsInitiator ? "initiator-to-recipient" : "recipient-to-initiator");
        var sendKey = DeriveKey(transferKey.Span, transferId,
            senderIsInitiator ? "recipient-to-initiator" : "initiator-to-recipient");
        using var decryptor = new AesGcm(receiveKey, AuthenticationTagBytes);
        using var encryptor = new AesGcm(sendKey, AuthenticationTagBytes);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(InactivityTimeout);
        var operationToken = deadline.Token;
        long written = 0;
        ulong nextIndex = 0;
        byte[]? finalDigest = null;
        var plaintext = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            await using (var destination = new FileStream(temporaryPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = ChunkBytes,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            }))
            {
                await foreach (var message in session.ReadMessagesAsync(operationToken).ConfigureAwait(false))
                {
                    operationToken.ThrowIfCancellationRequested();
                    var frame = ParseFrame(message, transferId, fileSize, nextIndex);
                    var plaintextLength = DecryptFrame(decryptor, frame, plaintext);
                    if (frame.Kind == DataFrame)
                    {
                        if (plaintextLength == 0 || plaintextLength > ChunkBytes ||
                            written > fileSize - plaintextLength)
                            throw new InvalidDataException("The received direct-file data exceeds its declared size.");
                        deadline.CancelAfter(InactivityTimeout);
                        if (skipRequested?.Invoke() != true)
                        {
                            await destination.WriteAsync(plaintext.AsMemory(0, plaintextLength), operationToken).ConfigureAwait(false);
                            hash.AppendData(plaintext, 0, plaintextLength);
                        }
                        written = checked(written + plaintextLength);
                        nextIndex = checked(nextIndex + 1);
                        if (written < fileSize) progress?.Report(written);
                        CryptographicOperations.ZeroMemory(plaintext.AsSpan(0, plaintextLength));
                        continue;
                    }

                    if (frame.Kind == SkipFrame && skipRequested is not null)
                    {
                        finalDigest = [];
                        break;
                    }
                    if (frame.Kind != FinalFrame || plaintextLength != 32 || written != fileSize)
                        throw new InvalidDataException("The direct-file final frame does not match the received content.");
                    if (skipRequested?.Invoke() == true)
                    {
                        finalDigest = [];
                        break;
                    }
                    finalDigest = [.. plaintext.AsSpan(0, plaintextLength)];
                    var actualDigest = hash.GetHashAndReset();
                    if (!CryptographicOperations.FixedTimeEquals(actualDigest, finalDigest))
                        throw new CryptographicException("The direct-file digest does not match.");
                    BeginFinalization(deadline, progress, fileSize);
                    await destination.FlushAsync(operationToken).ConfigureAwait(false);
                    destination.Flush(flushToDisk: true);
                    break;
                }
            }

            if (finalDigest is null) throw new EndOfStreamException("The direct-file transfer ended before its final frame.");
            operationToken.ThrowIfCancellationRequested();
            string? destinationPath = null;
            if (finalDigest.Length == 0 || skipRequested?.Invoke() == true)
                TryDelete(temporaryPath);
            else
            {
                destinationPath = DownloadFileSaver.MoveToAvailableName(temporaryPath, directory, safeName,
                    operationToken);
                onCommitted?.Invoke(destinationPath);
            }
            var receiptBuffer = ArrayPool<byte>.Shared.Rent(HeaderBytes + finalDigest.Length + AuthenticationTagBytes);
            try
            {
                var receiptLength = destinationPath is null
                    ? EncryptFrame(encryptor, transferId, fileSize, nextIndex, SkipFrame, [], receiptBuffer)
                    : EncryptFrame(encryptor, transferId, fileSize, nextIndex, ReceiptFrame, finalDigest, receiptBuffer);
                await session.SendMessageAsync(receiptBuffer.AsMemory(0, receiptLength), operationToken).ConfigureAwait(false);
                if (destinationPath is null) onCommitted?.Invoke(null);
                if (lastItem) await session.WaitForRemoteCloseAsync(operationToken).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(receiptBuffer);
                ArrayPool<byte>.Shared.Return(receiptBuffer);
            }
            if (destinationPath is not null) progress?.Report(fileSize);
            return destinationPath;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryDelete(temporaryPath);
            throw new IOException("The direct-file transfer made no progress before its inactivity timeout.");
        }
        catch
        {
            TryDelete(temporaryPath);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(receiveKey);
            CryptographicOperations.ZeroMemory(sendKey);
            CryptographicOperations.ZeroMemory(plaintext);
            ArrayPool<byte>.Shared.Return(plaintext);
            if (finalDigest is not null) CryptographicOperations.ZeroMemory(finalDigest);
        }
    }

    /// <summary>Starts the bounded save and receipt wait before reporting the full byte count to the application.</summary>
    internal static void BeginFinalization(CancellationTokenSource deadline, IProgress<long>? progress, long fileSize)
    {
        deadline.Token.ThrowIfCancellationRequested();
        deadline.CancelAfter(FinalizationTimeout);
        progress?.Report(fileSize);
    }

    private static async Task<bool> WaitForReceiptAsync(
        IDirectFileChannel session,
        AesGcm decryptor,
        Guid transferId,
        long fileSize,
        ulong chunkCount,
        byte[] expectedDigest,
        bool canSkip,
        CancellationToken cancellationToken)
    {
        var plaintext = ArrayPool<byte>.Shared.Rent(32);
        try
        {
            await foreach (var message in session.ReadMessagesAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frame = ParseFrame(message, transferId, fileSize, chunkCount);
                if (frame.Kind == SkipFrame && canSkip)
                {
                    DecryptFrame(decryptor, frame, plaintext);
                    return false;
                }
                if (frame.Kind != ReceiptFrame || expectedDigest.Length == 0)
                    throw new InvalidDataException("Unexpected direct-file frame after completion.");
                var receivedDigestLength = DecryptFrame(decryptor, frame, plaintext);
                if (receivedDigestLength != expectedDigest.Length ||
                    !CryptographicOperations.FixedTimeEquals(plaintext.AsSpan(0, receivedDigestLength), expectedDigest))
                    throw new CryptographicException("The recipient's direct-file receipt does not match the sent file.");
                return true;
            }

            throw new EndOfStreamException("The direct-file channel closed before the recipient confirmed the saved file.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            ArrayPool<byte>.Shared.Return(plaintext);
        }
    }

    private static int EncryptFrame(AesGcm encryptor, Guid transferId, long fileSize, ulong index, byte kind,
        ReadOnlySpan<byte> plaintext, Span<byte> frame)
    {
        if (plaintext.Length > MaximumPlaintextFrameBytes) throw new ArgumentOutOfRangeException(nameof(plaintext));
        var frameLength = checked(HeaderBytes + plaintext.Length + AuthenticationTagBytes);
        if (frame.Length < frameLength) throw new ArgumentException("The frame buffer is too small.", nameof(frame));
        WriteHeader(frame, transferId, fileSize, index, kind, plaintext.Length);
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], index);
        encryptor.Encrypt(nonce, plaintext, frame.Slice(HeaderBytes, plaintext.Length),
            frame.Slice(HeaderBytes + plaintext.Length, AuthenticationTagBytes), frame[..HeaderBytes]);
        return frameLength;
    }

    private static int DecryptFrame(AesGcm decryptor, ParsedFrame frame, Span<byte> plaintext)
    {
        if (plaintext.Length < frame.Ciphertext.Length) throw new ArgumentException("The plaintext buffer is too small.", nameof(plaintext));
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], frame.Index);
        decryptor.Decrypt(nonce, frame.Ciphertext.Span, frame.Tag.Span, plaintext[..frame.Ciphertext.Length], frame.Header.Span);
        return frame.Ciphertext.Length;
    }

    private static ParsedFrame ParseFrame(ReadOnlyMemory<byte> frameMemory, Guid expectedTransferId, long expectedSize,
        ulong expectedIndex)
    {
        var frame = frameMemory.Span;
        if (frame.Length < HeaderBytes + AuthenticationTagBytes || frame.Length > DirectMessageDataChannelSession.MaxFrameBytes ||
            BinaryPrimitives.ReadUInt32BigEndian(frame) != FrameMagic || frame[4] != ProtocolVersion)
            throw new InvalidDataException("The direct-file frame has an invalid header.");
        var kind = frame[5];
        var transferId = new Guid(frame.Slice(6, 16));
        var size = BinaryPrimitives.ReadInt64BigEndian(frame[22..]);
        var index = BinaryPrimitives.ReadUInt64BigEndian(frame[30..]);
        var cipherLength = BinaryPrimitives.ReadInt32BigEndian(frame[38..]);
        if (transferId != expectedTransferId || size != expectedSize || index != expectedIndex || cipherLength < 0 ||
            cipherLength != frame.Length - HeaderBytes - AuthenticationTagBytes || cipherLength > MaximumPlaintextFrameBytes)
            throw new InvalidDataException("The direct-file frame identity, order, or size is invalid.");
        if ((kind == DataFrame && cipherLength == 0) ||
            (kind is FinalFrame or ReceiptFrame && cipherLength != 32) ||
            (kind == SkipFrame && cipherLength != 0) ||
            kind is not (DataFrame or FinalFrame or ReceiptFrame or SkipFrame))
            throw new InvalidDataException("The direct-file frame type or payload length is invalid.");

        return new ParsedFrame(kind, index, frameMemory[..HeaderBytes],
            frameMemory.Slice(HeaderBytes, cipherLength), frameMemory[^AuthenticationTagBytes..]);
    }

    private static void WriteHeader(Span<byte> frame, Guid transferId, long fileSize, ulong index, byte kind,
        int cipherLength)
    {
        BinaryPrimitives.WriteUInt32BigEndian(frame, FrameMagic);
        frame[4] = ProtocolVersion;
        frame[5] = kind;
        transferId.TryWriteBytes(frame.Slice(6, 16));
        BinaryPrimitives.WriteInt64BigEndian(frame[22..], fileSize);
        BinaryPrimitives.WriteUInt64BigEndian(frame[30..], index);
        BinaryPrimitives.WriteInt32BigEndian(frame[38..], cipherLength);
    }

    private static byte[] DeriveKey(ReadOnlySpan<byte> transferKey, Guid transferId, string direction)
    {
        Span<byte> input = stackalloc byte[16 + 64];
        transferId.TryWriteBytes(input[..16]);
        var label = Encoding.ASCII.GetBytes($"RokatDirectFile/v1/{direction}");
        label.CopyTo(input[16..]);
        return HMACSHA256.HashData(transferKey, input[..(16 + label.Length)]);
    }

    private static void ValidateTransfer(Guid transferId, long fileSize, ReadOnlySpan<byte> transferKey)
    {
        if (transferId == Guid.Empty) throw new ArgumentException("A transfer ID is required.", nameof(transferId));
        ArgumentOutOfRangeException.ThrowIfNegative(fileSize);
        if (transferKey.Length != 32) throw new ArgumentException("A 256-bit transfer key is required.", nameof(transferKey));
    }

    private static string ValidateFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (fileName.Length > 255 || fileName is "." or ".." || Path.GetFileName(fileName) != fileName ||
            fileName.Any(character => Path.GetInvalidFileNameChars().Contains(character) || character is '/' or '\\'))
            throw new InvalidDataException("The received filename is invalid.");
        return fileName;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record ParsedFrame(byte Kind, ulong Index, ReadOnlyMemory<byte> Header,
        ReadOnlyMemory<byte> Ciphertext, ReadOnlyMemory<byte> Tag);
}
