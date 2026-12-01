namespace WhiteListApi.Tests;

using WhiteListApi.Storage;
using Xunit;

public class FlatFileMetadataValidatorTests
{
    [Fact]
    public void Validate_AcceptsMfIterationCount()
    {
        FlatFileMetadataValidator.Validate(new ParsedFlatFileMetadata { Iterations = 5000, TotalHashesCount = 1 });
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4999)]
    [InlineData(5001)]
    public void Validate_RejectsUnsupportedIterationCount(int iterations)
    {
        Assert.Throws<InvalidDataException>(() => FlatFileMetadataValidator.Validate(
            new ParsedFlatFileMetadata { Iterations = iterations, TotalHashesCount = 1 }));
    }
}
