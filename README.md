# PDFSub .NET SDK

[![NuGet version](https://img.shields.io/nuget/v/PDFSub.Sdk.svg)](https://www.nuget.org/packages/PDFSub.Sdk)
[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

Official .NET SDK for the [PDFSub API](https://pdfsub.com/api). Targets .NET 8, nullable annotations throughout, `HttpClient`-based with no external HTTP / JSON dependencies.

## Install

```bash
dotnet add package PDFSub.Sdk
```

## Quickstart

```csharp
using PDFSub;

var client = new PDFSubClient(Environment.GetEnvironmentVariable("PDFSUB_API_KEY")!);

var pdf = await client.Convert.PdfAsync(new
{
    source = new { url = "https://example.com" },
    format = "A4",
});

await File.WriteAllBytesAsync("example.pdf", pdf);
```

## Endpoints

```csharp
byte[] pdf  = await client.Convert.PdfAsync(new { source = new { url = "..." } });
byte[] png  = await client.Convert.ImageAsync(new { source = new { url = "..." }, target_format = "png" });
string text = await client.Convert.TextAsync(new { source = new { url = "..." } });
string md   = await client.Convert.MarkdownAsync(new { source = new { url = "..." } });

// Templates
var tpl = await client.Templates.CreateAsync(new
{
    name = "Invoice",
    body = "<h1>Invoice for {{ customer.name }}</h1>...",
});

// Async jobs
var job = await client.Jobs.WaitAsync(jobId);
```

## Webhook signature verification

```csharp
if (!PDFSubClient.VerifyWebhook(rawBody, Request.Headers["X-PDFSub-Signature"]!, secret))
{
    return Unauthorized();
}
// ... handle verified payload
```

## Configuration

```csharp
var client = new PDFSubClient(
    apiKey: "...",
    baseUrl: "https://pdfsub.com/api/v1",
    httpClient: myHttpClient,
    maxRetries: 3
);
```

## Errors

```csharp
try
{
    await client.Convert.PdfAsync(new { source = new { url = "..." } });
}
catch (PDFSubHttpException ex)
{
    Console.WriteLine($"{ex.Code} {ex.Status} {ex.RequestId} {ex.Message}");
}
```

## Docs

- API reference: <https://pdfsub.com/api/docs>
- This SDK's reference page: <https://pdfsub.com/api/docs/sdks/dotnet>
- Pricing: <https://pdfsub.com/pricing#api>

## License

Apache-2.0
