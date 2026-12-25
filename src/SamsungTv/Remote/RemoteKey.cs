namespace SamsungTv.Remote;

/// <summary>
/// Key codes accepted by the samsung.remote.control WebSocket channel.
/// Not exhaustive — the firmware accepts many more; these are the ones in common use.
/// </summary>
public static class RemoteKey
{
    // Power / source
    public const string Power = "KEY_POWER";
    public const string PowerOff = "KEY_POWEROFF";
    public const string Source = "KEY_SOURCE";
    public const string Hdmi = "KEY_HDMI";

    // Navigation
    public const string Up = "KEY_UP";
    public const string Down = "KEY_DOWN";
    public const string Left = "KEY_LEFT";
    public const string Right = "KEY_RIGHT";
    public const string Enter = "KEY_ENTER";
    public const string Return = "KEY_RETURN";
    public const string Exit = "KEY_EXIT";
    public const string Home = "KEY_HOME";
    public const string Menu = "KEY_MENU";
    public const string Tools = "KEY_TOOLS";
    public const string Info = "KEY_INFO";

    // Volume
    public const string VolumeUp = "KEY_VOLUP";
    public const string VolumeDown = "KEY_VOLDOWN";
    public const string Mute = "KEY_MUTE";

    // Channels
    public const string ChannelUp = "KEY_CHUP";
    public const string ChannelDown = "KEY_CHDOWN";
    public const string ChannelList = "KEY_CH_LIST";

    // Playback
    public const string Play = "KEY_PLAY";
    public const string Pause = "KEY_PAUSE";
    public const string Stop = "KEY_STOP";
    public const string Rewind = "KEY_REWIND";
    public const string FastForward = "KEY_FF";

    // Digits
    public static string Digit(int n) => n is >= 0 and <= 9
        ? $"KEY_{n}"
        : throw new ArgumentOutOfRangeException(nameof(n), n, "Digit must be 0-9.");
}
