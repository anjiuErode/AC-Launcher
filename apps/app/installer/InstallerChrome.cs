using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AclSetup
{
	internal abstract class InstallerChrome
	{
		[DllImport("gdi32.dll")]
		private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

		[DllImport("gdi32.dll")]
		private static extern bool DeleteObject(IntPtr handle);

		[DllImport("user32.dll")]
		private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);

		protected readonly Window window;
		private readonly Image hero;

		protected InstallerChrome()
		{
			using (var layout = OpenResource("AclSetup.Window"))
				window = (Window)XamlReader.Load(layout);

			var logo = LoadLogo();
			window.Icon = logo;
			Element<Image>("TitleLogo").Source = logo;
			hero = Element<Image>("HeroLogo");
			hero.Source = logo;

			var frame = Element<Border>("WindowFrame");
			frame.SizeChanged += (sender, args) => ApplyWindowCorners(frame);
			window.SourceInitialized += (sender, args) => ApplyWindowCorners(frame);
			window.DpiChanged += (sender, args) => window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
				new Action(() => ApplyWindowCorners(frame)));
			Element<Border>("TitleDrag").MouseLeftButtonDown += (sender, args) =>
			{
				if (args.ButtonState == MouseButtonState.Pressed)
					window.DragMove();
			};
			Element<Button>("MinimizeButton").Click += (sender, args) => window.WindowState = WindowState.Minimized;
		}

		public Window Window { get { return window; } }

		protected T Element<T>(string name) where T : FrameworkElement
		{
			return (T)window.FindName(name);
		}

		protected void RevealWindow()
		{
			Reveal(hero, 9, 820);
			Reveal(Element<Grid>("InstallerContent"), 12, 760);
		}

		protected static void Reveal(FrameworkElement element, double distance, int milliseconds)
		{
			if (!SystemParameters.ClientAreaAnimation)
				return;

			var offset = new TranslateTransform();
			var duration = new Duration(TimeSpan.FromMilliseconds(milliseconds));
			var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
			element.RenderTransform = offset;
			offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(distance, 0, duration)
			{
				EasingFunction = ease,
				FillBehavior = FillBehavior.Stop
			});
			element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.65, 1, duration)
			{
				EasingFunction = ease,
				FillBehavior = FillBehavior.Stop
			});

			var blur = new BlurEffect { Radius = 0 };
			var focus = new DoubleAnimationUsingKeyFrames { Duration = duration, FillBehavior = FillBehavior.Stop };
			focus.KeyFrames.Add(new EasingDoubleKeyFrame(3.5, KeyTime.FromPercent(0.42),
				new SineEase { EasingMode = EasingMode.EaseInOut }));
			focus.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1), ease));
			focus.Completed += (sender, args) =>
			{
				if (ReferenceEquals(element.Effect, blur))
					element.Effect = null;
			};
			element.Effect = blur;
			blur.BeginAnimation(BlurEffect.RadiusProperty, focus);
		}

		private static void ApplyWindowCorners(Border frame)
		{
			if (frame.ActualWidth <= 0 || frame.ActualHeight <= 0)
				return;

			var radius = frame.CornerRadius.TopLeft;
			frame.Clip = new RectangleGeometry(new Rect(0, 0, frame.ActualWidth, frame.ActualHeight), radius, radius);
			var source = PresentationSource.FromVisual(frame) as HwndSource;
			if (source == null || source.CompositionTarget == null)
				return;

			var scale = source.CompositionTarget.TransformToDevice;
			var region = CreateRoundRectRgn(0, 0,
				(int)Math.Ceiling(frame.ActualWidth * scale.M11) + 1,
				(int)Math.Ceiling(frame.ActualHeight * scale.M22) + 1,
				(int)Math.Round(radius * 2 * scale.M11),
				(int)Math.Round(radius * 2 * scale.M22));
			if (region != IntPtr.Zero && SetWindowRgn(source.Handle, region, true) == 0)
				DeleteObject(region);
		}

		private static Stream OpenResource(string name)
		{
			var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
			if (stream == null)
				throw new InvalidOperationException("缺少必要的界面资源。");
			return stream;
		}

		private static BitmapImage LoadLogo()
		{
			using (var stream = OpenResource("AclSetup.Logo"))
			{
				var logo = new BitmapImage();
				logo.BeginInit();
				logo.CacheOption = BitmapCacheOption.OnLoad;
				logo.StreamSource = stream;
				logo.EndInit();
				logo.Freeze();
				return logo;
			}
		}
	}
}
