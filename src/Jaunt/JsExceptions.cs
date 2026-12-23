using System;
using Jaunt.Runtime;

namespace Jaunt;

/// <summary>A JavaScript exception (ordinary <c>throw</c>) that reached the host.</summary>
/// <remarks>The engine stays usable afterwards; state changes made before the throw are not rolled back.</remarks>
public sealed class JsException : Exception
{
    /// <summary>JS error name (e.g. <c>TypeError</c>) or <c>"Error"</c> for non-Error values.</summary>
    public string Name { get; }
    /// <summary>JS error message (or the string form of the thrown value).</summary>
    public string ErrorMessage { get; }
    /// <summary>JS stack trace text (frames only).</summary>
    public string JsStackTrace { get; }
    /// <summary>
    /// The thrown value. Primitive values are always usable; object values stay valid only while the owning
    /// engine is alive.
    /// </summary>
    public JsValue ThrownValue { get; }

    internal JsException(string name, string message, string stack, JsValue thrown, Exception? inner)
        : base(name.Length > 0 ? $"{name}: {message}" : message, inner)
    {
        Name = name;
        ErrorMessage = message;
        JsStackTrace = stack;
        ThrownValue = thrown;
    }

    internal static JsException From(Realm realm, JsValue value)
    {
        if (value.IsObject && value.Ref is JsObject o)
        {
            string name = "Error", message = "", stack = "";
            try
            {
                var n = o.Get("name");
                if (n.IsString) name = n.AsStringUnchecked;
                else if (o is not JsError && o.Get("constructor") is { IsObject: true } c && c.AsObjectUnchecked.Get("name") is { IsString: true } cn && cn.AsStringUnchecked.Length > 0)
                    name = cn.AsStringUnchecked;
                var m = o.Get("message");
                if (m.IsString) message = m.AsStringUnchecked;
            }
            catch (JsThrowException) { }
            if (o is JsError error)
            {
                stack = error.StackTrace;
                if (name == "Error" && error.Name.Length > 0) name = error.Name;
                return new JsException(name, message, stack, value, error.HostException);
            }
            return new JsException(name, message.Length > 0 ? message : "[object " + o.ClassName + "]", stack, value, null);
        }
        return new JsException("", "Uncaught " + value.ToString(), "", value, null);
    }

    /// <summary>Describes a throw captured by a host bridge without executing getters, proxy traps or toString.</summary>
    public static JsException FromThrownValue(JsValue value)
    {
        if (!value.IsObject || value.Ref is not JsObject o)
            return new JsException("", "Uncaught " + value.ToString(), "", value, null);

        var error = o as JsError;
        var name = Text(o, "name");
        if (error != null && (name == null || name == "Error") && error.Name.Length > 0) name = error.Name;
        if (name == null && ReadData(o, "constructor").Ref is JsObject ctor && Text(ctor, "name") is { Length: > 0 } ctorName)
            name = ctorName;
        var message = Text(o, "message") ?? error?.MessageText;
        if (error == null && string.IsNullOrEmpty(message))
        {
            var code = ReadData(o, "code");
            message = code.IsString || code.IsNumber ? "code: " + code : value.ToString();
        }
        return new JsException(name ?? "Error", message ?? "", error?.StackTrace ?? "", value, error?.HostException);
    }

    private static string? Text(JsObject o, string key) => ReadData(o, key) is { IsString: true } v ? v.AsStringUnchecked : null;

    private static JsValue ReadData(JsObject? o, string key)
    {
        // Inspect only ordinary storage, with a bound even for very deep prototype chains.
        for (int i = 0; o != null && i < 32; i++, o = o.Proto)
        {
            int slot = o.FindOwn(key, out var flags);
            if (slot >= 0) return (flags & PropFlags.Accessor) == 0 ? o.ReadSlot(slot) : default;
        }
        return default;
    }
}

/// <summary>Kinds of resource limits enforced by the engine.</summary>
public enum JsLimitKind
{
    /// <summary>Wall-clock deadline of the root execution.</summary>
    Timeout,
    /// <summary>VM work units (see <see cref="JsLimits.MaxInstructions"/>).</summary>
    Instructions,
    /// <summary>Call/resume depth.</summary>
    StackDepth,
    /// <summary>Conservative tracked allocation budget.</summary>
    TrackedBytes,
    /// <summary>Output (JSON/DTO) size.</summary>
    OutputBytes,
    /// <summary>Pending job queue capacity.</summary>
    PendingJobs,
    /// <summary>Number of modules in the graph.</summary>
    Modules,
}

/// <summary>Raised when an execution exceeds a configured limit. The engine is faulted afterwards.</summary>
public sealed class JsLimitExceededException : Exception
{
    /// <summary>Which limit was exceeded.</summary>
    public JsLimitKind Kind { get; }
    /// <summary>Observed value when known (0 otherwise).</summary>
    public long Observed { get; }
    /// <summary>Configured limit when known (0 otherwise).</summary>
    public long Limit { get; }

    internal JsLimitExceededException(JsLimitKind kind, string message, long observed, long limit) : base(message)
    {
        Kind = kind;
        Observed = observed;
        Limit = limit;
    }
}

/// <summary>
/// Raised when a synchronous execution reached an asynchronous host function. The host delegate was not invoked;
/// prior JS side effects are not rolled back. Use the Async entry points instead.
/// </summary>
public sealed class JsAsyncRequiredException : InvalidOperationException
{
    /// <summary>Diagnostic code.</summary>
    public string Code => "AsyncRequired";
    internal JsAsyncRequiredException(string message) : base(message) { }
}

/// <summary>
/// The engine reached a state it cannot safely continue from (cancellation, unjoined async work, internal
/// error). The engine is faulted and must be disposed.
/// </summary>
public sealed class JsEngineFaultedException : InvalidOperationException
{
    /// <summary>Diagnostic code (e.g. <c>UnjoinedAsyncWork</c>, <c>InternalError</c>, <c>Faulted</c>).</summary>
    public string Code { get; }
    internal JsEngineFaultedException(string code, string message, Exception? inner = null) : base(message, inner) => Code = code;
}

/// <summary>DTO/JSON conversion failure, with the member path.</summary>
public sealed class JsConversionException : Exception
{
    /// <summary>Path of the failing member (e.g. <c>$.items[2].name</c>).</summary>
    public string Path { get; }
    internal JsConversionException(string path, string message) : base($"{message} (at {path})") => Path = path;
}
