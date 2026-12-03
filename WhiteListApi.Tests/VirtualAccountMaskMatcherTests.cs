namespace WhiteListApi.Tests;

using System.Runtime.InteropServices;
using System.Buffers.Binary;
using WhiteListApi.Core;
using WhiteListApi.Storage;
using Xunit;

public class VirtualAccountMaskMatcherTests
{
    [Fact]
    public void TryApplyMask_AppliesXAndYCorrectly()
    {
        // 26-znakowy rachunek
        string account = "94102010260000140201648043";
        // Maska: pierwsze 6 znaków stałe, potem 10 znaków Y (kopiowane z konta), potem 10 znaków X
        string mask = "941020YYYYYYYYYYXXXXXXXXXX";

        Span<char> output = stackalloc char[26];
        bool success = VirtualAccountMaskMatcher.TryApplyMask(account.AsSpan(), mask.AsSpan(), output);

        Assert.True(success);
        string result = new string(output);

        // Pierwsze 6 znaków: zgodne z maską i kontem (941020)
        Assert.Equal("941020", result[..6]);
        // Kolejne 10 znaków (indeksy 6..15): skopiowane z account (1026000014)
        Assert.Equal("1026000014", result.Substring(6, 10));
        // Ostatnie 10 znaków (indeksy 16..25): zamaskowane literami X
        Assert.Equal("XXXXXXXXXX", result.Substring(16, 10));
    }

    [Fact]
    public void TryApplyMask_AppliesLowercaseXAndYCorrectly()
    {
        string account = "94102010260000140201648043";
        string mask = "941020yyyyyyyyyyxxxxxxxxxx"; // małe litery y i x

        Span<char> output = stackalloc char[26];
        bool success = VirtualAccountMaskMatcher.TryApplyMask(account.AsSpan(), mask.AsSpan(), output);

        Assert.True(success);
        string result = new string(output);
        Assert.Equal("941020", result[..6]);
        Assert.Equal("1026000014", result.Substring(6, 10));
        Assert.Equal("XXXXXXXXXX", result.Substring(16, 10));
    }

    [Fact]
    public void TryApplyMask_ReturnsFalse_WhenFixedDigitsDoNotMatch()
    {
        string account = "94102010260000140201648043";
        // Maska dla innego banku (1050 zamiast 1020)
        string mask = "941050YYYYYYYYYYXXXXXXXXXX";

        Span<char> output = stackalloc char[26];
        bool success = VirtualAccountMaskMatcher.TryApplyMask(account.AsSpan(), mask.AsSpan(), output);

        Assert.False(success);
    }

    [Fact]
    public void TryApplyMask_ReturnsFalse_WhenLengthsAreInvalid()
    {
        Span<char> output = stackalloc char[26];
        Assert.False(VirtualAccountMaskMatcher.TryApplyMask("123", "941020YYYYYYYYYYXXXXXXXXXX", output));
        Assert.False(VirtualAccountMaskMatcher.TryApplyMask("94102010260000140201648043", "123", output));
    }

    [Fact]
    public void GetBankPrefixKey_ExtractsBankCodeCorrectly()
    {
        // W NRB pozycje 2..5 (indeksy 2, 3, 4, 5) to 4-cyfrowy identyfikator banku
        string account = "94102010260000140201648043";
        uint key = VirtualAccountMaskMatcher.GetBankPrefixKey(account.AsSpan());

        uint expected = ((uint)'1' << 24) | ((uint)'0' << 16) | ((uint)'2' << 8) | (uint)'0';
        Assert.Equal(expected, key);
    }

    [Fact]
    public void TryMatchAnyMask_MatchesVirtualAccountAgainstBinaryStore()
    {
        string date = "20261014";
        string nip = "5260250995";
        string realAccount = "94102010260000140201648043";
        string mask = "9410201026YYYYYYXXXXXXXXXX";

        // Obliczamy zamaskowane konto:
        Span<char> maskedAccount = stackalloc char[26];
        VirtualAccountMaskMatcher.TryApplyMask(realAccount.AsSpan(), mask.AsSpan(), maskedAccount);
        Assert.Equal("9410201026000014XXXXXXXXXX", new string(maskedAccount));

        // Obliczamy oczekiwany hash dla konta z maską (tak jak jest zapisany w pliku płaskim MF)
        Span<byte> expectedFullHash = stackalloc byte[64];
        WhiteListHasher.ComputeFullHash(date, nip, maskedAccount, expectedFullHash, iterations: 10);
        UInt128 expectedHash = BinaryPrimitives.ReadUInt128BigEndian(expectedFullHash[..16]);

        // Tworzymy tymczasowy plik binarny ze skrótem
        string tempBin = Path.GetTempFileName();
        string suffixPath = tempBin + ".suffix.bin";
        string orderPath = tempBin + ".order.bin";
        try
        {
            byte[] bytes = new byte[16];
            MemoryMarshal.Write(bytes, in expectedHash);
            File.WriteAllBytes(tempBin, bytes);
            File.WriteAllBytes(suffixPath, expectedFullHash[16..].ToArray());
            byte[] orderBytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(orderBytes, int.MinValue);
            File.WriteAllBytes(orderPath, orderBytes);

            using var store = new WhiteListBinaryStore(tempBin, iterations: 10);
            var matcher = new VirtualAccountMaskMatcher([mask]);

            // 1. Prawdziwe konto wirtualne powinno zostać dopasowane przez maskę
            bool matched = matcher.TryMatchAnyMask(date, nip, realAccount, store);
            Assert.True(matched);
            Assert.Equal(WhiteListHashMatch.Active, matcher.MatchAnyMask(date, nip, realAccount, store));

            // 2. Inny NIP nie powinien zostać dopasowany
            bool matchedOtherNip = matcher.TryMatchAnyMask(date, "1111111111", realAccount, store);
            Assert.False(matchedOtherNip);
            Assert.Equal(WhiteListHashMatch.None, matcher.MatchAnyMask(date, "1111111111", realAccount, store));

            // 3. Inne konto (np. z innym kodem banku) nie powinno zostać dopasowane
            string otherAccount = "61109010140000071219812874";
            bool matchedOtherAccount = matcher.TryMatchAnyMask(date, nip, otherAccount, store);
            Assert.False(matchedOtherAccount);
            Assert.Equal(WhiteListHashMatch.None, matcher.MatchAnyMask(date, nip, otherAccount, store));
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }

    [Fact]
    public void MatchAnyMask_ReturnsExemptAndPrioritizesActiveOverExempt()
    {
        string date = "20261014";
        string nip = "5260250995";
        string realAccount = "94102010260000140201648043";
        string exemptMask = "9410201026YYYYYYXXXXXXXXXX";
        string activeMask = "941020YYYYYYYYYYXXXXXXXXXX";

        Span<char> exemptMasked = stackalloc char[26];
        Span<char> activeMasked = stackalloc char[26];
        Assert.True(VirtualAccountMaskMatcher.TryApplyMask(realAccount, exemptMask, exemptMasked));
        Assert.True(VirtualAccountMaskMatcher.TryApplyMask(realAccount, activeMask, activeMasked));

        Span<byte> exemptFullHash = stackalloc byte[64];
        Span<byte> activeFullHash = stackalloc byte[64];
        WhiteListHasher.ComputeFullHash(date, nip, exemptMasked, exemptFullHash, iterations: 10);
        WhiteListHasher.ComputeFullHash(date, nip, activeMasked, activeFullHash, iterations: 10);

        UInt128 exemptPrefix = BinaryPrimitives.ReadUInt128BigEndian(exemptFullHash[..16]);
        UInt128 activePrefix = BinaryPrimitives.ReadUInt128BigEndian(activeFullHash[..16]);

        string tempBin = Path.GetTempFileName();
        string suffixPath = tempBin + ".suffix.bin";
        string orderPath = tempBin + ".order.bin";
        try
        {
            byte[] singlePrefix = new byte[16];
            MemoryMarshal.Write(singlePrefix, in exemptPrefix);
            File.WriteAllBytes(tempBin, singlePrefix);
            File.WriteAllBytes(suffixPath, exemptFullHash[16..].ToArray());
            byte[] singleOrder = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(singleOrder, 0);
            File.WriteAllBytes(orderPath, singleOrder);

            using (var exemptStore = new WhiteListBinaryStore(tempBin, iterations: 10))
            {
                var matcher = new VirtualAccountMaskMatcher([exemptMask]);
                Assert.Equal(WhiteListHashMatch.Exempt, matcher.MatchAnyMask(date, nip, realAccount, exemptStore));
                Assert.False(matcher.TryMatchAnyMask(date, nip, realAccount, exemptStore));
            }

            // Gdy obie maski pasują, Active ma pierwszeństwo niezależnie od kolejności masek.
            bool exemptFirst = exemptPrefix <= activePrefix;
            byte[] twoPrefixes = new byte[32];
            byte[] twoSuffixes = new byte[96];
            byte[] twoOrders = new byte[2 * sizeof(int)];
            if (exemptFirst)
            {
                MemoryMarshal.Write(twoPrefixes.AsSpan(0, 16), in exemptPrefix);
                MemoryMarshal.Write(twoPrefixes.AsSpan(16, 16), in activePrefix);
                exemptFullHash[16..].CopyTo(twoSuffixes.AsSpan(0, 48));
                activeFullHash[16..].CopyTo(twoSuffixes.AsSpan(48, 48));
                BinaryPrimitives.WriteInt32LittleEndian(twoOrders.AsSpan(0, 4), 0);
                BinaryPrimitives.WriteInt32LittleEndian(twoOrders.AsSpan(4, 4), int.MinValue | 1);
            }
            else
            {
                MemoryMarshal.Write(twoPrefixes.AsSpan(0, 16), in activePrefix);
                MemoryMarshal.Write(twoPrefixes.AsSpan(16, 16), in exemptPrefix);
                activeFullHash[16..].CopyTo(twoSuffixes.AsSpan(0, 48));
                exemptFullHash[16..].CopyTo(twoSuffixes.AsSpan(48, 48));
                BinaryPrimitives.WriteInt32LittleEndian(twoOrders.AsSpan(0, 4), int.MinValue);
                BinaryPrimitives.WriteInt32LittleEndian(twoOrders.AsSpan(4, 4), 1);
            }

            File.WriteAllBytes(tempBin, twoPrefixes);
            File.WriteAllBytes(suffixPath, twoSuffixes);
            File.WriteAllBytes(orderPath, twoOrders);

            using var bothStore = new WhiteListBinaryStore(tempBin, iterations: 10);
            var bothMatcher = new VirtualAccountMaskMatcher([exemptMask, activeMask]);
            Assert.Equal(WhiteListHashMatch.Active, bothMatcher.MatchAnyMask(date, nip, realAccount, bothStore));
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }
}
