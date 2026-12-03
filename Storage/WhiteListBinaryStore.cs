namespace WhiteListApi.Storage;

using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;

public enum WhiteListHashMatch
{
    None = 0,
    Active = 1,
    Exempt = 2
}

public sealed class WhiteListBinaryStore : IDisposable
{
    private const int Sha512SuffixBytes = 48;
    private const int SourceIndexBytes = sizeof(int);

    private readonly MemoryMappedFile? _mmf;
    private readonly MemoryMappedViewAccessor? _accessor;
    private readonly MemoryMappedFile? _suffixMmf;
    private readonly MemoryMappedViewAccessor? _suffixAccessor;
    private readonly MemoryMappedFile? _orderMmf;
    private readonly MemoryMappedViewAccessor? _orderAccessor;
    private readonly unsafe byte* _pointer;
    private readonly unsafe byte* _suffixPointer;
    private readonly unsafe byte* _orderPointer;
    private readonly int _elementsCount;

    public int Iterations { get; }
    public int ElementsCount => _elementsCount;
    public unsafe bool HasFullHashSidecar => _suffixPointer != null && _orderPointer != null;

    // Prefix-only mode remains available for legacy diagnostics and tests.
    // Production snapshot registration uses the expected-count overload, which requires all sidecars.
    public unsafe WhiteListBinaryStore(string filePath, int iterations = 5000)
        : this(filePath, iterations, expectedElementsCount: null, requireFullHashSidecars: false)
    {
    }

    internal unsafe WhiteListBinaryStore(string filePath, int iterations, int expectedElementsCount)
        : this(filePath, iterations, expectedElementsCount, requireFullHashSidecars: true)
    {
    }

    internal unsafe WhiteListBinaryStore(
        string filePath,
        int iterations,
        int expectedElementsCount,
        bool requireFullHashSidecars)
        : this(filePath, iterations, (int?)expectedElementsCount, requireFullHashSidecars)
    {
    }

    private unsafe WhiteListBinaryStore(
        string filePath,
        int iterations,
        int? expectedElementsCount,
        bool requireFullHashSidecars)
    {
        if (iterations is < 1 or > 5000)
            throw new InvalidDataException("Liczba transformacji musi mieścić się w zakresie 1–5000.");

        Iterations = iterations;
        var fileInfo = new FileInfo(filePath);
        long fileLength = fileInfo.Length;
        if (fileLength == 0 || fileLength % sizeof(UInt128) != 0)
            throw new InvalidDataException("Plik hashy jest pusty albo jego długość nie jest wielokrotnością 16 bajtów.");

        long elementsCount = fileLength / sizeof(UInt128);
        if (elementsCount > int.MaxValue)
            throw new InvalidDataException("Plik hashy zawiera więcej elementów, niż obsługuje indeks magazynu.");
        if (expectedElementsCount is int expected && expected != elementsCount)
            throw new InvalidDataException($"Liczba hashy w pliku ({elementsCount}) nie zgadza się z metadanymi ({expected}).");

        _elementsCount = (int)elementsCount;
        FlatFileArtifactPaths artifacts = FlatFileArtifactPaths.FromBinaryPath(filePath);
        bool hasSuffix = File.Exists(artifacts.SuffixPath);
        bool hasOrder = File.Exists(artifacts.OrderPath);
        if (hasSuffix != hasOrder)
            throw new InvalidDataException("Snapshot ma tylko jeden z wymaganych sidecarów SHA-512.");
        if (requireFullHashSidecars && !hasSuffix)
            throw new InvalidDataException("Snapshot nie zawiera sidecarów pełnych skrótów SHA-512.");

        long suffixLength = 0;
        long orderLength = 0;
        if (hasSuffix)
        {
            suffixLength = new FileInfo(artifacts.SuffixPath).Length;
            orderLength = new FileInfo(artifacts.OrderPath).Length;
            if (suffixLength != elementsCount * Sha512SuffixBytes)
                throw new InvalidDataException("Długość sidecaru suffixów nie zgadza się z indeksem UInt128.");
            if (orderLength != elementsCount * SourceIndexBytes)
                throw new InvalidDataException("Długość sidecaru kolejności nie zgadza się z indeksem UInt128.");
        }

        MemoryMappedFile mmf = MemoryMappedFile.CreateFromFile(
            filePath, FileMode.Open, mapName: null, 0, MemoryMappedFileAccess.Read);
        MemoryMappedViewAccessor? accessor = null;
        MemoryMappedFile? suffixMmf = null;
        MemoryMappedViewAccessor? suffixAccessor = null;
        MemoryMappedFile? orderMmf = null;
        MemoryMappedViewAccessor? orderAccessor = null;
        byte* pointer = null;
        byte* suffixPointer = null;
        byte* orderPointer = null;
        try
        {
            accessor = mmf.CreateViewAccessor(0, fileLength, MemoryMappedFileAccess.Read);
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            var hashes = new ReadOnlySpan<UInt128>(pointer, _elementsCount);
            for (int i = 1; i < hashes.Length; i++)
            {
                if (hashes[i] < hashes[i - 1])
                    throw new InvalidDataException("Plik hashy nie jest posortowany rosnąco.");
            }

            if (hasSuffix)
            {
                suffixMmf = MemoryMappedFile.CreateFromFile(
                    artifacts.SuffixPath, FileMode.Open, mapName: null, 0, MemoryMappedFileAccess.Read);
                suffixAccessor = suffixMmf.CreateViewAccessor(0, suffixLength, MemoryMappedFileAccess.Read);
                suffixAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref suffixPointer);

                orderMmf = MemoryMappedFile.CreateFromFile(
                    artifacts.OrderPath, FileMode.Open, mapName: null, 0, MemoryMappedFileAccess.Read);
                orderAccessor = orderMmf.CreateViewAccessor(0, orderLength, MemoryMappedFileAccess.Read);
                orderAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref orderPointer);

                for (int i = 0; i < _elementsCount; i++)
                {
                    int encodedSourceIndex = BinaryPrimitives.ReadInt32LittleEndian(
                        new ReadOnlySpan<byte>(orderPointer + ((long)i * SourceIndexBytes), SourceIndexBytes));
                    int sourceIndex = encodedSourceIndex & int.MaxValue;
                    if ((uint)sourceIndex >= (uint)_elementsCount)
                        throw new InvalidDataException("Sidecar kolejności zawiera indeks poza zakresem.");
                }
            }
        }
        catch
        {
            if (orderPointer != null && orderAccessor is not null)
                orderAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
            if (suffixPointer != null && suffixAccessor is not null)
                suffixAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
            if (pointer != null && accessor is not null)
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            orderAccessor?.Dispose();
            orderMmf?.Dispose();
            suffixAccessor?.Dispose();
            suffixMmf?.Dispose();
            accessor?.Dispose();
            mmf.Dispose();
            throw;
        }

        _mmf = mmf;
        _accessor = accessor ?? throw new InvalidOperationException("Nie utworzono mapowania pliku hashy.");
        _suffixMmf = suffixMmf;
        _suffixAccessor = suffixAccessor;
        _orderMmf = orderMmf;
        _orderAccessor = orderAccessor;
        _pointer = pointer;
        _suffixPointer = suffixPointer;
        _orderPointer = orderPointer;
    }

    public unsafe bool ContainsHash(UInt128 targetHash)
    {
        if (_pointer == null || _elementsCount == 0)
            return false;
        return new ReadOnlySpan<UInt128>(_pointer, _elementsCount).BinarySearch(targetHash) >= 0;
    }

    public WhiteListHashMatch MatchFullHash(ReadOnlySpan<byte> fullHash)
        => MatchFullHashCore(fullHash, activeOnly: false);

    public bool ContainsFullHash(ReadOnlySpan<byte> fullHash)
        => MatchFullHashCore(fullHash, activeOnly: false) != WhiteListHashMatch.None;

    public bool ContainsActiveFullHash(ReadOnlySpan<byte> fullHash)
        => MatchFullHashCore(fullHash, activeOnly: true) == WhiteListHashMatch.Active;

    private unsafe WhiteListHashMatch MatchFullHashCore(ReadOnlySpan<byte> fullHash, bool activeOnly)
    {
        if (fullHash.Length != 64)
            throw new ArgumentException("Pełny skrót SHA-512 musi mieć 64 bajty.", nameof(fullHash));
        if (!HasFullHashSidecar || _elementsCount == 0)
            throw new InvalidOperationException("Magazyn nie ma sidecarów pełnego SHA-512.");

        UInt128 prefix = BinaryPrimitives.ReadUInt128BigEndian(fullHash[..16]);
        var hashes = new ReadOnlySpan<UInt128>(_pointer, _elementsCount);
        int index = hashes.BinarySearch(prefix);
        if (index < 0)
            return WhiteListHashMatch.None;

        while (index > 0 && hashes[index - 1] == prefix)
            index--;

        bool foundExempt = false;
        for (; index < _elementsCount && hashes[index] == prefix; index++)
        {
            int encodedSourceIndex = BinaryPrimitives.ReadInt32LittleEndian(
                new ReadOnlySpan<byte>(_orderPointer + ((long)index * SourceIndexBytes), SourceIndexBytes));
            bool isActive = encodedSourceIndex < 0;
            if (activeOnly && !isActive)
                continue;

            int sourceIndex = encodedSourceIndex & int.MaxValue;
            var suffix = new ReadOnlySpan<byte>(
                _suffixPointer + ((long)sourceIndex * Sha512SuffixBytes), Sha512SuffixBytes);
            if (fullHash[16..].SequenceEqual(suffix))
            {
                if (isActive)
                    return WhiteListHashMatch.Active;

                foundExempt = true;
            }
        }

        return foundExempt ? WhiteListHashMatch.Exempt : WhiteListHashMatch.None;
    }

    public unsafe void Dispose()
    {
        if (_orderPointer != null && _orderAccessor is not null)
            _orderAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
        if (_suffixPointer != null && _suffixAccessor is not null)
            _suffixAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
        if (_pointer != null && _accessor is not null)
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        _orderAccessor?.Dispose();
        _orderMmf?.Dispose();
        _suffixAccessor?.Dispose();
        _suffixMmf?.Dispose();
        _accessor?.Dispose();
        _mmf?.Dispose();
    }
}
