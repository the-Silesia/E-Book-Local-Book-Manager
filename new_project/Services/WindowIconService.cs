using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.IO;

namespace new_project.Services;

internal static class WindowIconService
{
    public static string GetIconFileName(ElementTheme theme) =>
        theme == ElementTheme.Light ? "icon-dark.ico" : "icon.ico";

    public static string GetIconPath(ElementTheme theme) =>
        Path.Combine(AppContext.BaseDirectory, "Assets", GetIconFileName(theme));

    public static BitmapImage GetIconImage(ElementTheme theme) =>
        new(new Uri($"ms-appx:///Assets/{GetIconFileName(theme)}"));
}
