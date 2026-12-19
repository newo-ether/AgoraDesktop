using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

// Mirrors the normalization and structured-detail cases of Android
// app GenerationErrorPresentationTest.
public sealed class GenerationErrorTextTests
{
    [Theory]
    [InlineData("connection closed")]
    [InlineData("Connection Closed")]
    [InlineData("Required SETTINGS preface not received")]
    public void KnownTransportDetailsAreCaseInsensitiveAndLocalized(string detail)
    {
        Assert.Equal(ToolStrings.Get("en", "generation_error_connection_closed"),
            GenerationErrorText.Normalize("en", detail));
    }

    [Fact]
    public void KnownTransportDetailNamesCoverEachOwnedResource()
    {
        Assert.Equal(ToolStrings.Get("en", "generation_error_connection_refused"),
            GenerationErrorText.Normalize("en", "Connection refused"));
        Assert.Equal(ToolStrings.Get("en", "generation_error_connection_reset"),
            GenerationErrorText.Normalize("en", "connection reset"));
        Assert.Equal(ToolStrings.Get("en", "generation_error_unknown_host"),
            GenerationErrorText.Normalize("en", "Unknown host"));
        Assert.Equal(ToolStrings.Get("en", "generation_error_tls_failure"),
            GenerationErrorText.Normalize("en", "TLS handshake failed"));
        Assert.Equal("Provider-specific failure",
            GenerationErrorText.Normalize("en", "provider-specific failure"));
    }

    [Fact]
    public void PlainProseIsSentenceCasedWithoutRewritingOpaqueDiagnostics()
    {
        Assert.Equal("Connection closed", GenerationErrorText.NormalizeDetail("connection closed"));
        Assert.Equal("Already Correct", GenerationErrorText.NormalizeDetail("Already Correct"));
        Assert.Equal("{\"error\":\"bad\"}", GenerationErrorText.NormalizeDetail("{\"error\":\"bad\"}"));
        Assert.Equal("invalid_request_error", GenerationErrorText.NormalizeDetail("invalid_request_error"));
        Assert.Equal("invalid_request_error: bad request",
            GenerationErrorText.NormalizeDetail("invalid_request_error: bad request"));
        Assert.Equal("https://example.com/error",
            GenerationErrorText.NormalizeDetail("https://example.com/error"));
    }

    [Fact]
    public void PersistedNetworkWrapperDelegatesItsDetailToTheLocalizedBoundary()
    {
        Assert.Equal(ToolStrings.Get("en", "generation_error_connection_closed"),
            GenerationErrorText.Normalize("en", "Network error (0): connection closed"));
    }

    [Fact]
    public void PersistedNetworkJsonDisplaysOneDecodedHumanMessage()
    {
        string detail = "【账户余额不足】当前可用余额 $0.57\n" +
            "按量计费需要可用余额 > 0 才能发起请求。\n" +
            "去充值：https://api.lmuai.com/purchase?recharge=1";
        const string rawJson = """{"balance":0.57287809,"code":"INSUFFICIENT_BALANCE","error":{"code":"INSUFFICIENT_BALANCE","message":"【账户余额不足】当前可用余额 $0.57\n按量计费需要可用余额 \u003e 0 才能发起请求。\n去充值：https://api.lmuai.com/purchase?recharge=1","type":"billing_error"},"message":"duplicate envelope message","reason":"insufficient balance"}""";
        Assert.Equal(
            ToolStrings.Get("en", "generation_error_network_http", 403, detail),
            GenerationErrorText.Normalize("en", "Network error (403): " + rawJson));
    }

    [Fact]
    public void PersistedNetworkWrapperExtractsPrimitiveErrorValue()
    {
        Assert.Equal(
            ToolStrings.Get("en", "generation_error_network_http", 400, "Invalid JSON"),
            GenerationErrorText.Normalize("en", """Network error (400): {"error":"Invalid JSON"}"""));
    }

    [Fact]
    public void StructuredErrorExtractionUsesSupportedPrecedenceAndSafeFallback()
    {
        Assert.Equal("nested", GenerationErrorText.ExtractStructuredProviderHttpErrorMessage(
            """{"error":{"message":"nested"},"message":"top","reason":"reason"}"""));
        Assert.Equal("top", GenerationErrorText.ExtractStructuredProviderHttpErrorMessage(
            """{"message":"top","reason":"reason"}"""));
        Assert.Equal("Invalid JSON", GenerationErrorText.ExtractStructuredProviderHttpErrorMessage(
            """{"error":"Invalid JSON"}"""));
        Assert.Equal("detail", GenerationErrorText.ExtractStructuredProviderHttpErrorMessage(
            """{"detail":"detail"}"""));
        Assert.Equal("description", GenerationErrorText.ExtractStructuredProviderHttpErrorMessage(
            """{"error_description":"description"}"""));
        Assert.Equal("root message", GenerationErrorText.ExtractStructuredProviderHttpErrorMessage(
            "\"root message\""));
        Assert.Equal("reason", GenerationErrorText.ExtractStructuredProviderHttpErrorMessage(
            """{"reason":"reason"}"""));
        Assert.Null(GenerationErrorText.ExtractStructuredProviderHttpErrorMessage("{bad"));
        Assert.Null(GenerationErrorText.ExtractStructuredProviderHttpErrorMessage("""["message"]"""));
        Assert.Null(GenerationErrorText.ExtractStructuredProviderHttpErrorMessage("""{"code":"opaque"}"""));
    }
}
