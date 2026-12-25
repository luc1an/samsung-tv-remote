namespace SamsungTv.FakeTv;

/// <summary>
/// Console output for the fake. The whole value of this program is watching what a client
/// actually puts on the wire, so requests and frames are printed verbatim and colour-coded by
/// which interface they arrived on.
/// </summary>
public static class Log
{
    private static readonly Lock Gate = new();

    public static void Http(string message) => Write(ConsoleColor.Cyan, "http", message);
    public static void Dial(string message) => Write(ConsoleColor.Magenta, "dial", message);
    public static void Channel(string message) => Write(ConsoleColor.Yellow, "ws  ", message);
    public static void Upnp(string message) => Write(ConsoleColor.Green, "upnp", message);
    public static void Ssdp(string message) => Write(ConsoleColor.Blue, "ssdp", message);
    public static void State(string message) => Write(ConsoleColor.White, "tv  ", message);
    public static void Warn(string message) => Write(ConsoleColor.Red, "warn", message);

    /// <summary>
    /// A deliberate reproduction of a documented firmware quirk. Called out separately because
    /// "it did nothing" is the single most expensive failure mode in this protocol.
    /// </summary>
    public static void Quirk(string message) => Write(ConsoleColor.DarkYellow, "QUIRK", message);

    private static void Write(ConsoleColor colour, string tag, string message)
    {
        lock (Gate)
        {
            var previous = Console.ForegroundColor;
            Console.ForegroundColor = colour;
            Console.Write($"{DateTime.Now:HH:mm:ss} {tag} ");
            Console.ForegroundColor = previous;
            Console.WriteLine(message);
        }
    }
}
