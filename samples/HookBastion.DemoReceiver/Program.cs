namespace HookBastion.DemoReceiver;

/// <summary>
/// Entry point for the HookBastion demo webhook receiver.
/// </summary>
public static class Program
{
    /// <summary>
    /// Starts the demo receiver web application.
    /// </summary>
    public static void Main(string[] args)
    {
        DemoReceiverApp.Build(args).Run();
    }
}
