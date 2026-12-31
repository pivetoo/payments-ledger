using Npgsql;

namespace PaymentsLedger.Api;

internal static class RequestErrors
{
    /// <summary>Text that cannot be read or stored, such as a null character, is the caller's mistake.</summary>
    public static int GetStatusCode(Exception exception) => exception switch
    {
        BadHttpRequestException badRequest => badRequest.StatusCode,
        InvalidDataException => StatusCodes.Status400BadRequest,
        PostgresException { SqlState: PostgresErrorCodes.CharacterNotInRepertoire } => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status500InternalServerError
    };
}
