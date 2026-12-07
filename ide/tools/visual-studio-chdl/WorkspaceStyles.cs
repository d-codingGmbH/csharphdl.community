using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;

namespace Chdl.VisualStudio
{
    internal static class WorkspaceStyles
    {
        internal static void Apply(Control control)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            control.UseLayoutRounding = true; control.SnapsToDevicePixels = true;
            control.SetResourceReference(Control.BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
            control.SetResourceReference(Control.ForegroundProperty, VsBrushes.ToolWindowTextKey);
            control.SetBinding(ImageThemingUtilities.ImageBackgroundColorProperty, new Binding("Background.Color") { Source = control });
        }
        internal static void Button(Button button)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            button.SetResourceReference(FrameworkElement.StyleProperty, VsResourceKeys.ButtonStyleKey);
            button.Padding = new Thickness(7, 3, 7, 3);
            button.MinHeight = 26;
        }
        internal static void Tab(TabItem tab)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var style = new Style(typeof(TabItem));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 3, 10, 3)));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 0, 2)));
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = RelativeSource.TemplatedParent });
            border.SetBinding(Border.BorderBrushProperty, new Binding("BorderBrush") { RelativeSource = RelativeSource.TemplatedParent });
            border.SetBinding(Border.BorderThicknessProperty, new Binding("BorderThickness") { RelativeSource = RelativeSource.TemplatedParent });
            border.SetBinding(Border.PaddingProperty, new Binding("Padding") { RelativeSource = RelativeSource.TemplatedParent });
            var header = new FrameworkElementFactory(typeof(ContentPresenter)); header.SetValue(ContentPresenter.ContentSourceProperty, "Header"); border.AppendChild(header);
            style.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(TabItem)) { VisualTree = border }));
            var selected = new Trigger { Property = TabItem.IsSelectedProperty, Value = true };
            selected.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension(VsBrushes.HighlightKey))); style.Triggers.Add(selected);
            var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            focused.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension(VsBrushes.HighlightKey))); style.Triggers.Add(focused);
            tab.Style = style;
            tab.SetResourceReference(Control.ForegroundProperty, VsBrushes.ToolWindowTextKey);
            var caption = new FrameworkElementFactory(typeof(TextBlock));
            caption.SetBinding(TextBlock.TextProperty, new Binding());
            caption.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.ToolWindowTextKey);
            tab.HeaderTemplate = new DataTemplate { VisualTree = caption };
        }
        internal static void Tabs(TabControl tabs)
        {
            Apply(tabs); tabs.TabStripPlacement = Dock.Top;
            var layout = new FrameworkElementFactory(typeof(DockPanel)); layout.SetValue(DockPanel.LastChildFillProperty, true);
            var headers = new FrameworkElementFactory(typeof(TabPanel)); headers.SetValue(Panel.IsItemsHostProperty, true); headers.SetValue(DockPanel.DockProperty, Dock.Top);
            layout.AppendChild(headers);
            var content = new FrameworkElementFactory(typeof(ContentPresenter)) { Name = "PART_SelectedContentHost" }; content.SetValue(ContentPresenter.ContentSourceProperty, "SelectedContent"); layout.AppendChild(content);
            tabs.Template = new ControlTemplate(typeof(TabControl)) { VisualTree = layout };
        }
        internal static ToolBar Toolbar()
        {
            var bar = new WorkspaceToolBar { Padding = new Thickness(2, 0, 2, 0), BorderThickness = new Thickness(0), MinHeight = 28 };
            ToolBarTray.SetIsLocked(bar, true); Apply(bar); return bar;
        }
        private sealed class WorkspaceToolBar : ToolBar
        {
            public override void OnApplyTemplate()
            {
                base.OnApplyTemplate();
                var overflow = GetTemplateChild("OverflowGrid") as FrameworkElement;
                if (overflow != null) overflow.SetBinding(UIElement.VisibilityProperty,
                    new Binding(nameof(HasOverflowItems)) { Source = this, Converter = new BooleanToVisibilityConverter() });
                var toggle = GetTemplateChild("OverflowButton") as Control;
                if (toggle != null)
                {
                    toggle.SetResourceReference(Control.BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
                    toggle.SetResourceReference(Control.ForegroundProperty, VsBrushes.ToolWindowTextKey);
                }
            }
        }
        internal static Button Icon(string label, ImageMoniker moniker)
        {
            var image = new CrispImage { Moniker = moniker, Width = 16, Height = 16 };
            var button = new Button { Content = image, ToolTip = label, Padding = new Thickness(4), Width = 26, Height = 26, Margin = new Thickness(0) };
            button.SetResourceReference(FrameworkElement.StyleProperty, ToolBar.ButtonStyleKey);
            button.SetResourceReference(Control.ForegroundProperty, VsBrushes.ToolWindowTextKey);
            System.Windows.Automation.AutomationProperties.SetName(button, label);
            return button;
        }
        private static Color Resource(object key, Color fallback)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var brush = Application.Current.TryFindResource(key) as SolidColorBrush;
            return brush == null ? fallback : brush.Color;
        }
        internal static Color Background { get { return Resource(VsBrushes.ToolWindowBackgroundKey, SystemColors.WindowColor); } }
        private static string Hex(Color color) { return "#" + color.R.ToString("x2") + color.G.ToString("x2") + color.B.ToString("x2"); }
        private static Color Mix(Color a, Color b, int percent)
        {
            return Color.FromRgb((byte)((a.R * (100 - percent) + b.R * percent) / 100),
                (byte)((a.G * (100 - percent) + b.G * percent) / 100), (byte)((a.B * (100 - percent) + b.B * percent) / 100));
        }
        internal static object Palette()
        {
            var background = Background;
            var foreground = Resource(VsBrushes.ToolWindowTextKey, SystemColors.WindowTextColor);
            var accent = Resource(VsBrushes.HighlightKey, SystemColors.HighlightColor);
            bool light = background.R * 299 + background.G * 587 + background.B * 114 >= 128000;
            string theme = SystemParameters.HighContrast ? (light ? "high-contrast-light" : "high-contrast") : (light ? "light" : "dark");
            return new { theme, colors = new Dictionary<string, string> {
                { "background", Hex(background) }, { "foreground", Hex(foreground) },
                { "line", Hex(SystemParameters.HighContrast ? foreground : Mix(background, foreground, 45)) },
                { "accent", Hex(accent) }, { "selection", Hex(Mix(background, accent, 18)) } } };
        }
    }
}
