namespace Re.GameFamilies.Content;

/// <summary>A package-source failure with a stable category so a surface can react without
/// parsing the message. Callers catch the specific type or read a verification code.</summary>
public class PackageSourceException : Exception
{
    /// <summary>Creates a failure with a message and optional inner cause.</summary>
    public PackageSourceException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>The requested package or version does not exist.</summary>
public class PackageNotFoundException : PackageSourceException
{
    /// <summary>Creates a not-found failure naming the requested package.</summary>
    public PackageNotFoundException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>The source refused the request with a rate limit.</summary>
public class PackageRateLimitedException : PackageSourceException
{
    /// <summary>Creates a rate-limit failure.</summary>
    public PackageRateLimitedException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>The request could not reach the source or the source failed unexpectedly.</summary>
public class PackageNetworkException : PackageSourceException
{
    /// <summary>Creates a network or server failure.</summary>
    public PackageNetworkException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>A response broke an origin, size, identity or archive rule. <see cref="Code"/> is a
/// stable code across messages.</summary>
public class PackageVerificationException : PackageSourceException
{
    /// <summary>Creates a verification failure with a stable code.</summary>
    public PackageVerificationException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }

    /// <summary>The stable failure code.</summary>
    public string Code { get; }
}

/// <summary>The stable codes a <see cref="PackageVerificationException"/> can carry.</summary>
public static class PackageVerificationCodes
{
    /// <summary>A target used before any redirect is not an allowed HTTPS origin.</summary>
    public const string Host = "PACKAGE_SOURCE_HOST";

    /// <summary>A redirect target or redirect sequence broke the origin/limit policy.</summary>
    public const string Redirect = "PACKAGE_SOURCE_REDIRECT";

    /// <summary>A response or archive exceeded the configured byte cap.</summary>
    public const string Size = "PACKAGE_SOURCE_SIZE";

    /// <summary>A response or archive manifest described a different package identity.</summary>
    public const string Identity = "PACKAGE_SOURCE_IDENTITY";

    /// <summary>A digest comparison failed or a digest is missing.</summary>
    public const string Digest = "PACKAGE_SOURCE_DIGEST";

    /// <summary>An archive has a missing, malformed or unreadable manifest.</summary>
    public const string Manifest = "PACKAGE_SOURCE_MANIFEST";
}
