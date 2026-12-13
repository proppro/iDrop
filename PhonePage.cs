using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Luma;

// Only the generic, embedded document is cacheable. Pairing data is sent
// separately in the URL fragment and authenticated POST messages.
internal static class PhonePage {
    private sealed class Representation(byte[] data) {
        public readonly byte[] Bytes = data;
        public readonly EntityTagHeaderValue Tag = new('"' + Convert.ToHexString(SHA256.HashData(data)) + '"');
    }

    private static readonly Representation Plain = new(Encoding.UTF8.GetBytes(
        Resource("phone.html")
            .Replace("/*CIPHER*/", Resource("cipher.js"))
            .Replace("/*ROUTES*/", Resource("routes.js"))
            .Replace("/*RTC*/", Resource("rtc.js"))
            .Replace("/*PAIR*/", Resource("pair.js"))
            .Replace("/*TRANSFER*/", Resource("transfer.js"))
            .Replace("/*QR_READER*/", Resource("qr-reader.js"))));
    private static readonly Lazy<Representation> Compressed = new(() => {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true))
            gzip.Write(Plain.Bytes);
        return new Representation(output.ToArray());
    });

    internal static string Resource(string name) {
        var assembly = typeof(PhonePage).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("." + name, StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
        return reader.ReadToEnd();
    }

    public static Task Send(HttpContext context) {
        var request = context.Request.GetTypedHeaders();
        var response = context.Response;
        bool gzip = request.AcceptEncoding?.Any(x =>
            x.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && (x.Quality ?? 1) > 0) == true;
        var page = gzip ? Compressed.Value : Plain;
        response.Headers.CacheControl = "private, no-cache";
        response.Headers.Vary = "Accept-Encoding";
        response.GetTypedHeaders().ETag = page.Tag;
        if (request.IfNoneMatch?.Any(tag => tag.Compare(page.Tag, false)) == true) {
            response.StatusCode = StatusCodes.Status304NotModified;
            return Task.CompletedTask;
        }
        response.ContentType = "text/html; charset=utf-8";
        if (gzip) response.Headers.ContentEncoding = "gzip";
        response.ContentLength = page.Bytes.Length;
        return response.Body.WriteAsync(page.Bytes, context.RequestAborted).AsTask();
    }
}
