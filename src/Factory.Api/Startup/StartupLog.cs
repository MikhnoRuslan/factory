namespace Factory.Api.Startup;

internal static partial class StartupLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Configuration: {Problem}")]
    public static partial void ConfigurationProblem(this ILogger logger, string problem);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Local mode has no sign-in, so the API must listen on loopback only, but it is set to {Url}. Use http://localhost:<port>.")]
    public static partial void NonLoopbackUrl(this ILogger logger, string url);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Check}: {Message}")]
    public static partial void CheckOk(this ILogger logger, string check, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Check}: {Message}")]
    public static partial void CheckWarning(this ILogger logger, string check, string message);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Check}: {Message}")]
    public static partial void CheckFailed(this ILogger logger, string check, string message);

    [LoggerMessage(Level = LogLevel.Information, Message = "factory db: reachable at {Where}")]
    public static partial void DbReachable(this ILogger logger, string where);

    [LoggerMessage(Level = LogLevel.Information, Message = "factory db: {Where}, applied migrations: {Applied}")]
    public static partial void DbMigrated(this ILogger logger, string where, string applied);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "factory db: cannot reach {Where}: {Reason}. Start it with ./factory.ps1 up, or fix ConnectionStrings:FactoryDb.")]
    public static partial void DbUnreachable(this ILogger logger, string where, string reason);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The factory cannot start, fix the problems above.")]
    public static partial void CannotStart(this ILogger logger);
}
