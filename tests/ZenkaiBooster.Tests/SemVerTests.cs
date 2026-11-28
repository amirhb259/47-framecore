using ZenkaiBooster.Update;

namespace ZenkaiBooster.Tests;

public class SemVerTests
{
    [Theory]
    [InlineData("2.0.0", 2, 0, 0, null)]
    [InlineData("v2.0.0", 2, 0, 0, null)]
    [InlineData("V10.20.30", 10, 20, 30, null)]
    [InlineData("1.2.3-beta.1", 1, 2, 3, "beta.1")]
    [InlineData("1.2.3-rc.1+build.5", 1, 2, 3, "rc.1")]
    [InlineData(" 1.0.0 ", 1, 0, 0, null)]
    public void TryParse_accepts_valid_versions(string s, int major, int minor, int patch, string? pre)
    {
        Assert.True(SemVer.TryParse(s, out var v));
        Assert.Equal((major, minor, patch, pre), v);
    }

    [Theory]
    [InlineData("")]
    [InlineData("2")]
    [InlineData("2.0")]
    [InlineData("2.0.0.0")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0-01")]
    [InlineData("a.b.c")]
    [InlineData("vv1.0.0")]
    public void TryParse_rejects_invalid_versions(string s)
    {
        Assert.False(SemVer.TryParse(s, out _));
    }

    [Fact]
    public void Compare_follows_semver_precedence_including_prereleases()
    {
        // Order from the SemVer 2.0 specification, §11.
        string[] ordered =
        {
            "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11",
            "1.0.0-rc.1", "1.0.0", "1.0.1", "1.1.0", "2.0.0-rc.1", "2.0.0", "10.0.0"
        };
        for (int i = 0; i < ordered.Length; i++)
        for (int j = 0; j < ordered.Length; j++)
        {
            int expected = Math.Sign(i.CompareTo(j));
            Assert.True(expected == Math.Sign(SemVer.Compare(ordered[i], ordered[j])),
                $"Compare({ordered[i]}, {ordered[j]}) should be {expected}");
        }
    }

    [Fact]
    public void Compare_ignores_v_prefix_and_build_metadata()
    {
        Assert.Equal(0, SemVer.Compare("v2.0.0", "2.0.0"));
        Assert.Equal(0, SemVer.Compare("2.0.0+abc123", "2.0.0"));
    }

    [Fact]
    public void Invalid_versions_never_look_newer()
    {
        Assert.True(SemVer.Compare("garbage", "0.0.1") < 0);
        Assert.True(SemVer.Compare("2.0.0", "99") > 0);
    }
}
