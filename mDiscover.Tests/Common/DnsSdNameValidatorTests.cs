using mDiscover.Core.Common;

namespace mDiscover.Tests.Common;

public class DnsSdNameValidatorTests
{
    [Theory]
    [InlineData("_http._tcp", "_http._tcp.local")]
    [InlineData("_http._tcp.", "_http._tcp.local")]
    [InlineData("_http._tcp.local", "_http._tcp.local")]
    [InlineData("_http._tcp.local.", "_http._tcp.local")]
    [InlineData("  _airplay._tcp.LOCAL.  ", "_airplay._tcp.LOCAL")]
    [InlineData("_dns-sd._udp.local", "_dns-sd._udp.local")]
    [InlineData("_rrkSD02jpiAwI4Qh._usp-agt-mqtt._tcp.local", "_rrkSD02jpiAwI4Qh._usp-agt-mqtt._tcp.local")]
    [InlineData("_printer._sub._http._tcp.local.", "_printer._sub._http._tcp.local")]
    [InlineData("_ipp._tcp.corp.example.com.", "_ipp._tcp.corp.example.com")]
    public void TryNormalizeServiceType_ValidInput_ReturnsNormalized(string input, string expected)
    {
        var ok = DnsSdNameValidator.TryNormalizeServiceType(input, out var normalized);

        Assert.True(ok);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("...")]
    [InlineData("local")]
    [InlineData("local.")]
    [InlineData("._http._tcp.local")]
    [InlineData("_http.._tcp.local")]
    [InlineData("_._tcp.local")]
    [InlineData("http._tcp.local")]
    [InlineData("_http._sctp.local")]
    [InlineData("_services._dns-sd._udp.local")]
    [InlineData("_services._dns-sd._udp.")]
    [InlineData("_http ._tcp.local")]
    [InlineData("_http\t._tcp.local")]
    [InlineData("_http\0._tcp.local")]
    public void TryNormalizeServiceType_InvalidOrRootPtr_ReturnsFalse(string? input)
    {
        var ok = DnsSdNameValidator.TryNormalizeServiceType(input, out var normalized);

        Assert.False(ok);
        Assert.Equal(string.Empty, normalized);
    }

    [Fact]
    public void TryNormalizeServiceType_OverlongLabelOrName_ReturnsFalse()
    {
        var overlongLabel = "_" + new string('a', 63) + "._tcp.local";
        Assert.False(DnsSdNameValidator.TryNormalizeServiceType(overlongLabel, out _));

        var overlongName = "_" + new string('a', 50) + "." + new string('b', 50) + "." + new string('c', 50) + "." + new string('d', 50) + "." + new string('e', 50) + "._http._tcp.local";
        Assert.False(DnsSdNameValidator.TryNormalizeServiceType(overlongName, out _));
    }

    [Theory]
    [InlineData("_rrkSD02jpiAwI4Qh._usp-agt-mqtt._tcp.local", "_usp-agt-mqtt._tcp.local")]
    [InlineData("_printer._sub._http._tcp.local.", "_http._tcp.local")]
    [InlineData("_sub._ipp._tcp.corp.example.com", "_ipp._tcp.corp.example.com")]
    public void TryExtractBaseServiceType_Subtype_ReturnsBaseType(string input, string expectedBase)
    {
        var ok = DnsSdNameValidator.TryExtractBaseServiceType(input, out var baseType);

        Assert.True(ok);
        Assert.Equal(expectedBase, baseType);
    }

    [Theory]
    [InlineData("_http._tcp.local")]
    [InlineData("_http._tcp")]
    [InlineData(".")]
    [InlineData("")]
    public void TryExtractBaseServiceType_BaseOrInvalid_ReturnsFalse(string input)
    {
        var ok = DnsSdNameValidator.TryExtractBaseServiceType(input, out var baseType);

        Assert.False(ok);
        Assert.Equal(string.Empty, baseType);
    }

    [Theory]
    [InlineData("My Printer._ipp._tcp.local")]
    [InlineData("HP LaserJet (1.2)._ipp._tcp.local.")]
    [InlineData("Living Room Apple TV._airplay._tcp.local")]
    [InlineData("nas._smb._tcp.corp.example.com")]
    public void IsValidInstancePath_ValidInput_ReturnsTrue(string input) => Assert.True(DnsSdNameValidator.IsValidInstancePath(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("_ipp._tcp.local")]
    [InlineData("._ipp._tcp.local")]
    [InlineData("My Printer._ipp._tcp")]
    [InlineData("My Printer.ipp._tcp.local")]
    [InlineData("My Printer._ipp._tcp.local\0")]
    [InlineData("My Printer._ipp._tcp.bad domain")]
    public void IsValidInstancePath_InvalidInput_ReturnsFalse(string? input) => Assert.False(DnsSdNameValidator.IsValidInstancePath(input));

    [Theory]
    [InlineData("printer.local", "printer.local")]
    [InlineData("printer.local.", "printer.local")]
    [InlineData("  nas-01.corp.example.com.  ", "nas-01.corp.example.com")]
    public void TryNormalizeHostName_ValidInput_ReturnsNormalized(string input, string expected)
    {
        var ok = DnsSdNameValidator.TryNormalizeHostName(input, out var normalized);

        Assert.True(ok);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("...")]
    [InlineData("host..local")]
    [InlineData(".host.local")]
    [InlineData("bad host.local")]
    [InlineData("host\0.local")]
    public void TryNormalizeHostName_InvalidInput_ReturnsFalse(string? input)
    {
        var ok = DnsSdNameValidator.TryNormalizeHostName(input, out var normalized);

        Assert.False(ok);
        Assert.Equal(string.Empty, normalized);
    }
}
