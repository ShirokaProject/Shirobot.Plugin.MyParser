using ShiroBot.AvaloniaSdk;

namespace Shirobot.Plugin.MyParser.CardRendering;

internal static class CardRenderSettings
{
    public static double Dpi => ControlRenderOptions.Default.Dpi * 1.5;
}
