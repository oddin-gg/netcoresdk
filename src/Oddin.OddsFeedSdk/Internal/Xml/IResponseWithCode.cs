namespace Oddin.OddsFeedSdk.Internal.Xml;

/// <summary>A REST response that carries the API's response code.</summary>
internal interface IResponseWithCode
{
    string? response_code { get; }
}
