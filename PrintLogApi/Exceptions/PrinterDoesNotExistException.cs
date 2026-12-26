namespace PrintLogApi.Exceptions;

public class PrinterDoesNotExistException : Exception
{
    public PrinterDoesNotExistException()
    {
    }

    public PrinterDoesNotExistException(string message) : base(message)
    {
    }

    public PrinterDoesNotExistException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
