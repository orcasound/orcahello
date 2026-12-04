using Azure;
using System;

namespace NotificationSystem.Utilities;

internal static class TableStorageRetry
{
    // Retry transport failures and transient service responses, not invalid requests or authorization failures.
    internal static bool IsTransient(Exception error) =>
        error is TimeoutException ||
        error is RequestFailedException { Status: 0 or 408 or 429 or 500 or 502 or 503 or 504 };
}
