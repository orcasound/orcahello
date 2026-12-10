using Azure;
using System;

namespace NotificationSystem.Utilities
{
    internal static class TableStorageErrors
    {
        /// <summary>
        /// Determines whether a Table Storage request failure can be retried.
        /// </summary>
        internal static bool IsTransient(Exception error) =>
            error is RequestFailedException requestError &&
            (requestError.Status is 0 or 408 or 429 || requestError.Status >= 500);
    }
}
