using System;
using DALSA.SaperaLT.SapClassBasic;

namespace SapCameraApp.Helpers;

public sealed class SaperaException : Exception
{
    public string Operation { get; }
    public SapStatus StatusCode { get; }
    public string StatusMessage { get; }

    public SaperaException(string operation, SapStatus statusCode, string statusMessage)
        : base($"{operation} failed: {statusMessage} (code={statusCode})")
    {
        Operation = operation;
        StatusCode = statusCode;
        StatusMessage = statusMessage;
    }

    public SaperaException(string operation, string message, Exception inner)
        : base($"{operation} failed: {message}", inner)
    {
        Operation = operation;
        StatusCode = SapStatus.SOFTWARE_ERROR;
        StatusMessage = message;
    }
}
