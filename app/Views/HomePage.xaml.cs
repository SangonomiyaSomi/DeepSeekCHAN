using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeepSeekCHAN.Views;

public sealed partial class HomePage : Page
{
    // home.png 已裁掉透明边：865 × 1567
    private const double ImageAspect = 1567.0 / 865.0;

    public HomePage()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 立绘高度 = 页高 - 100（上下各 50 px），宽度等比；右列随之为 Auto，
    /// 左列正好止于立绘左缘，因此文字在左列居中时左右留白相等。
    /// </summary>
    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = Root.ActualWidth;
        var height = Root.ActualHeight;
        if (width <= 0 || height <= 0) return;

        var imageHeight = Math.Max(0, height - 100);
        var imageWidth = imageHeight / ImageAspect;
        if (imageWidth > width * 0.5)
        {
            imageWidth = width * 0.5;
            imageHeight = imageWidth * ImageAspect;
        }

        if (Math.Abs(MascotImage.Width - imageWidth) > 0.5)
        {
            MascotImage.Width = imageWidth;
            MascotImage.Height = imageHeight;
        }
    }
}
