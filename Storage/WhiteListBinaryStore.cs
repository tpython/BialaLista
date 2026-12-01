namespace WhiteListApi.Storage;

using System.IO.MemoryMappedFiles;

public sealed class WhiteListBinaryStore : IDisposable
{
    private readonly MemoryMappedFile? _mmf;
    private readonly MemoryMappedViewAccessor? _accessor;
    private readonly unsafe byte* _pointer;
    private readonly int _elementsCount;

    public int Iterations { get; }
    public int ElementsCount => _elementsCount;

    public unsafe WhiteListBinaryStore(string filePath, int iterations = 5000)
        : this(filePath, iterations, expectedElementsCount: null)
    {
    }

    internal unsafe WhiteListBinaryStore(string filePath, int iterations, int expectedElementsCount)
        : this(filePath, iterations, (int?)expectedElementsCount)
    {
    }

    private unsafe WhiteListBinaryStore(string filePath, int iterations, int? expectedElementsCount)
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

        MemoryMappedFile mmf = MemoryMappedFile.CreateFromFile(
            filePath, FileMode.Open, mapName: null, 0, MemoryMappedFileAccess.Read);
        MemoryMappedViewAccessor? accessor = null;
        byte* pointer = null;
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
        }
        catch
        {
            if (pointer != null && accessor is not null)
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            accessor?.Dispose();
            mmf.Dispose();
            throw;
        }

        _mmf = mmf;
        _accessor = accessor ?? throw new InvalidOperationException("Nie utworzono mapowania pliku hashy.");
        _pointer = pointer;
    }

    public unsafe bool ContainsHash(UInt128 targetHash)
    {
        if (_pointer == null || _elementsCount == 0) return false;
        var span = new ReadOnlySpan<UInt128>(_pointer, _elementsCount);
        return span.BinarySearch(targetHash) >= 0;
    }

    public unsafe void Dispose()
    {
        if (_pointer != null && _accessor != null)
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
        _accessor?.Dispose();
        _mmf?.Dispose();
    }
}
