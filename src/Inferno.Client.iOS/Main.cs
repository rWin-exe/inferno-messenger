using UIKit;

namespace Inferno.Client.iOS;

public static class Application
{
    public static void Main(string[] args) =>
        UIApplication.Main(args, null, typeof(AppDelegate));
}
