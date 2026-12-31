using System.Globalization;
using System.Net;
using Oddin.OddsFeedSdk.API.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>The result of a successful API call, as the stream of results hands it on.</summary>
internal sealed class RequestResult<TData> : IRequestResult<TData>
    where TData : class
{
    private RequestResult(
        TData? data,
        HttpStatusCode responseCode,
        string rawData,
        CultureInfo? culture,
        int bodyBytes)
    {
        Data = data;
        ResponseCode = responseCode;
        RawData = rawData;
        Culture = culture;
        BodyBytes = bodyBytes;
    }

    public TData? Data { get; }

    public bool Successful => true;

    public string Message => string.Empty;

    public HttpStatusCode ResponseCode { get; }

    public string RawData { get; }

    public CultureInfo? Culture { get; }

    /// <summary>The bytes of the body as they were read; the stream counts its limits in these.</summary>
    internal int BodyBytes { get; }

    internal static RequestResult<TData> Success(
        TData? data,
        HttpStatusCode responseCode,
        string rawData,
        CultureInfo? culture,
        int bodyBytes)
        => new(data, responseCode, rawData, culture, bodyBytes);
}
