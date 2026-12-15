using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class ValveKeyValuesTests
{
    [Fact]
    public void ReadsQuotedEscapedAndNestedValues()
    {
        var document = ValveKeyValues.Parse("""
            // a comment
            "root"
            {
                "plain" "value"
                "escaped" "a\"b\\c"
                "child" { "number" "1" }
                unquoted token
            }
            """);

        var root = ValveKeyValues.Object(document, "root")!;
        ValveKeyValues.String(root, "plain").Should().Be("value");
        ValveKeyValues.String(root, "escaped").Should().Be("a\"b\\c");
        ValveKeyValues.String(ValveKeyValues.Object(root, "child"), "number").Should().Be("1");
        ValveKeyValues.String(root, "unquoted").Should().Be("token");
    }

    [Fact]
    public void ThrowsOnAnUnterminatedString()
    {
        var act = () => ValveKeyValues.Parse("\"root\" { \"key\" \"value }");

        act.Should().Throw<FormatException>();
    }
}
