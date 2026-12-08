using System.ComponentModel;
using Gleaner.Core.Common;

namespace Gleaner.Tests.Common;

public sealed class SecretProtectorTests
{
    [Theory]
    [InlineData("password")]
    [InlineData("pässwörd 비밀번호 🔑")]
    [InlineData(" leading and trailing spaces ")]
    [InlineData("dpapi:looks-protected-but-is-plain")]
    [InlineData("\0\t\r\n")]
    public void ProtectThenUnprotect_Roundtrips(string plain)
    {
        string protectedValue = SecretProtector.Protect(plain);

        Assert.StartsWith("dpapi:", protectedValue);
        Assert.True(SecretProtector.IsProtected(protectedValue));
        Assert.DoesNotContain(plain.Trim(), protectedValue[6..], StringComparison.Ordinal);
        Assert.NotEmpty(Convert.FromBase64String(protectedValue[6..]));
        Assert.Equal(plain, SecretProtector.Unprotect(protectedValue));
    }

    [Fact]
    public void Protect_IsRandomizedButBothValuesDecrypt()
    {
        string a = SecretProtector.Protect("same");
        string b = SecretProtector.Protect("same");
        Assert.NotEqual(a, b);
        Assert.Equal("same", SecretProtector.Unprotect(a));
        Assert.Equal("same", SecretProtector.Unprotect(b));
    }

    [Fact]
    public void LongSecrets_Roundtrip()
    {
        string plain = string.Concat(Enumerable.Repeat("0123456789abcdef😀", 1000));
        Assert.Equal(plain, SecretProtector.Unprotect(SecretProtector.Protect(plain)));
    }

    /// <summary>
    /// A value without the prefix is a password stored without encryption: typed into settings.json by hand, or one that
    /// Windows could not encrypt. It works as it is, and encrypting it (as the settings store does when it loads the file)
    /// keeps the same password.
    /// </summary>
    [Theory]
    [InlineData("plain text")]
    [InlineData("")]
    [InlineData("DPAPI:case-matters")]
    [InlineData(" dpapi:leading-space")]
    public void Unprotect_ValuesWithoutPrefix_ArePassedThrough(string value)
    {
        Assert.Equal(value, SecretProtector.Unprotect(value));
        Assert.False(SecretProtector.IsProtected(value));

        string encrypted = SecretProtector.Protect(value);
        Assert.True(SecretProtector.IsProtected(encrypted));
        Assert.Equal(value, SecretProtector.Unprotect(encrypted));
    }

    [Theory]
    [InlineData("dpapi:")]
    [InlineData("dpapi:!!!not base64!!!")]
    [InlineData("dpapi:AAAA")]
    [InlineData("dpapi:AQIDBAUGBwgJ")]
    [InlineData("dpapi:AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA")]
    public void Unprotect_Garbage_ReturnsEmpty(string value)
    {
        Assert.Equal("", SecretProtector.Unprotect(value));
    }

    [Fact]
    public void Unprotect_TamperedValue_ReturnsEmpty()
    {
        string protectedValue = SecretProtector.Protect("secret");
        byte[] blob = Convert.FromBase64String(protectedValue[6..]);
        blob[blob.Length / 2] ^= 0x01;
        Assert.Equal("", SecretProtector.Unprotect("dpapi:" + Convert.ToBase64String(blob)));
        Assert.Equal("", SecretProtector.Unprotect("dpapi:" + Convert.ToBase64String(blob[..^4])));
    }

    [Fact]
    public void NullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => SecretProtector.Protect(null!));
        Assert.Throws<ArgumentNullException>(() => SecretProtector.Unprotect(null!));
        Assert.False(SecretProtector.IsProtected(null));
    }

    [Fact]
    public void ConcurrentUse_IsSafe()
    {
        Parallel.For(0, 64, i =>
        {
            string plain = "secret-" + i;
            Assert.Equal(plain, SecretProtector.Unprotect(SecretProtector.Protect(plain)));
        });
    }

    [Fact]
    public void Protect_EmptyString_Roundtrips()
    {
        var ex = Record.Exception(() => SecretProtector.Unprotect(SecretProtector.Protect("")));
        Assert.False(ex is Win32Exception, ex?.Message);
        Assert.Equal("", SecretProtector.Unprotect(SecretProtector.Protect("")));
    }

    [Fact]
    public void Protect_EmptyString_IsTheBarePrefix()
    {
        Assert.Equal("dpapi:", SecretProtector.Protect(""));
        Assert.Equal("", SecretProtector.Unprotect("dpapi:"));
    }
}
