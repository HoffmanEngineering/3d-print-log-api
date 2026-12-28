namespace PrintLogApi.Exceptions;

public class UserCannotAccessApiKeyException : Exception
{
    public UserCannotAccessApiKeyException()
    {
    }

    public UserCannotAccessApiKeyException(string message) : base(message)
    {
    }

    public UserCannotAccessApiKeyException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
