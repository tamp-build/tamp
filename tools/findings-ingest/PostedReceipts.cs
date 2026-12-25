namespace FindingsIngest;

/// <summary>
/// A scan-run receipt says "succeeded", and findings shows the scan as done because of it. So evidence that
/// findings refused gets none (tamp#255).
/// </summary>
internal static class PostedReceipts
{
    /// <summary>Adds the receipt if <paramref name="status"/>, the answer to posting its evidence, is 200 or 201.</summary>
    public static void AddIfAccepted<T>(this List<T> receipts, int status, T receipt)
    {
        if (status is 200 or 201) receipts.Add(receipt);
    }
}
