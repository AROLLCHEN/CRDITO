namespace Lcsc2Ad.Providers.Lcsc;

public sealed class LcscApiException : Exception
{
    public LcscApiException(string errorCode, string message, bool recoverable, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        Recoverable = recoverable;
        RetryAfter = retryAfter;
    }

    public string ErrorCode { get; }
    public bool Recoverable { get; }
    public TimeSpan? RetryAfter { get; }
}
