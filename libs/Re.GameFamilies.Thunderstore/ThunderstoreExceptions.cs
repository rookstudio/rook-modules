namespace Re.GameFamilies.Thunderstore;

/// <summary>A Thunderstore failure with a stable category so a surface can react without parsing
/// the message. Callers catch the specific type or read a verification code.</summary>
public class ThunderstoreException : Exception
{
    /// <summary>Creates a failure with a message and optional inner cause.</summary>
    public ThunderstoreException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>The requested package or version does not exist.</summary>
public sealed class ThunderstoreNotFoundException : ThunderstoreException
{
    /// <summary>Creates a not-found failure naming the requested package.</summary>
    public ThunderstoreNotFoundException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>Thunderstore refused the request with HTTP 429.</summary>
public sealed class ThunderstoreRateLimitedException : ThunderstoreException
{
    /// <summary>Creates a rate-limit failure.</summary>
    public ThunderstoreRateLimitedException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>The request could not reach Thunderstore or Thunderstore failed unexpectedly.</summary>
public sealed class ThunderstoreNetworkException : ThunderstoreException
{
    /// <summary>Creates a network or server failure.</summary>
    public ThunderstoreNetworkException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>A response broke an origin, size, identity or archive rule. <see cref="Code"/> is one
/// of the <see cref="ThunderstoreVerificationCodes"/> constants and is stable across messages.</summary>
public sealed class ThunderstoreVerificationException : ThunderstoreException
{
    /// <summary>Creates a verification failure with a stable code.</summary>
    public ThunderstoreVerificationException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }

    /// <summary>The stable failure code.</summary>
    public string Code { get; }
}

/// <summary>The stable codes a <see cref="ThunderstoreVerificationException"/> can carry.</summary>
public static class ThunderstoreVerificationCodes
{
    /// <summary>A target used before any redirect is not an allowed HTTPS origin.</summary>
    public const string Host = "THUNDERSTORE_HOST";

    /// <summary>A redirect target or redirect sequence broke the origin/limit policy.</summary>
    public const string Redirect = "THUNDERSTORE_REDIRECT";

    /// <summary>A response or archive exceeded the configured byte cap.</summary>
    public const string Size = "THUNDERSTORE_SIZE";

    /// <summary>A response or archive manifest described a different package identity.</summary>
    public const string Identity = "THUNDERSTORE_IDENTITY";

    /// <summary>A digest comparison failed or a digest is missing.</summary>
    public const string Digest = "THUNDERSTORE_DIGEST";

    /// <summary>An archive has a missing, malformed or unreadable manifest.</summary>
    public const string Manifest = "THUNDERSTORE_MANIFEST";
}
