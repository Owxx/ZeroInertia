using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SystemOptimizer.Components
{
    public partial class ToggleSwitch : UserControl
    {
        public static readonly DependencyProperty IsCheckedProperty =
            DependencyProperty.Register(nameof(IsChecked), typeof(bool), typeof(ToggleSwitch),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnIsCheckedChanged));

        public static readonly DependencyProperty LabelProperty =
            DependencyProperty.Register(nameof(Label), typeof(string), typeof(ToggleSwitch),
                new PropertyMetadata(string.Empty, OnLabelChanged));

        public bool IsChecked
        {
            get => (bool)GetValue(IsCheckedProperty);
            set => SetValue(IsCheckedProperty, value);
        }

        public string Label
        {
            get => (string)GetValue(LabelProperty);
            set => SetValue(LabelProperty, value);
        }

        public event EventHandler<bool>? Toggled;

        public ToggleSwitch()
        {
            InitializeComponent();
            Loaded += (_, _) => UpdateVisualState(false);
        }

        private static void OnIsCheckedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ToggleSwitch toggle)
            {
                toggle.Toggled?.Invoke(toggle, (bool)e.NewValue);
                toggle.UpdateVisualState(true);
                if (UIElementAutomationPeer.FromElement(toggle) is ToggleSwitchAutomationPeer peer)
                    peer.RaiseToggled((bool)e.OldValue, (bool)e.NewValue);
            }
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new ToggleSwitchAutomationPeer(this);

        private static void OnLabelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ToggleSwitch toggle)
            {
                string val = (string)e.NewValue;
                toggle.LabelText.Text = val;
                toggle.LabelText.Visibility = string.IsNullOrEmpty(val) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void Track_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!IsEnabled) return;
            Focus();
            IsChecked = !IsChecked;
            e.Handled = true;
        }

        private void Control_KeyDown(object sender, KeyEventArgs e)
        {
            if (!IsEnabled) return;
            if (e.Key == Key.Space || e.Key == Key.Enter)
            {
                IsChecked = !IsChecked;
                e.Handled = true;
            }
        }

        private void Control_MouseEnter(object sender, MouseEventArgs e) => UpdateVisualState(false);
        private void Control_MouseLeave(object sender, MouseEventArgs e) => UpdateVisualState(false);
        private void Control_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateVisualState(false);
        private void Control_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateVisualState(false);
        private void Control_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateVisualState(false);

        internal static bool ShouldAnimate(bool animateRequested, bool clientAreaAnimation)
            => animateRequested && clientAreaAnimation;

        public void UpdateVisualState(bool animate)
        {
            AutomationProperties.SetItemStatus(this, IsChecked ? "On" : "Off");
            if (!IsLoaded) return;

            double targetX = IsChecked ? 18.0 : 0.0;
            string trackResourceKey = IsChecked ? "AccentDim" : (IsMouseOver ? "BgHover" : "BgInput");
            string thumbResourceKey = IsChecked ? "AccentPrimary" : (IsMouseOver ? "TextPrimary" : "TextSecondary");
            string borderResourceKey = IsKeyboardFocused
                ? "BorderFocus"
                : (IsChecked || IsMouseOver ? "AccentPrimary" : "BorderActive");

            if (ShouldAnimate(animate, SystemParameters.ClientAreaAnimation))
            {
                var slideAnim = new DoubleAnimation
                {
                    To = targetX,
                    Duration = TimeSpan.FromMilliseconds(120),
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };
                ThumbTranslate.BeginAnimation(TranslateTransform.XProperty, slideAnim);
            }
            else
            {
                ThumbTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                ThumbTranslate.X = targetX;
            }

            Track.SetResourceReference(Border.BackgroundProperty, trackResourceKey);
            Track.SetResourceReference(Border.BorderBrushProperty, borderResourceKey);
            Thumb.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, thumbResourceKey);
            Opacity = IsEnabled ? 1.0 : 0.40;
            Cursor = IsEnabled ? Cursors.Hand : Cursors.Arrow;
        }
    }

    internal sealed class ToggleSwitchAutomationPeer(ToggleSwitch owner) : UserControlAutomationPeer(owner), IToggleProvider
    {
        private ToggleSwitch Switch => (ToggleSwitch)Owner;

        public ToggleState ToggleState => ToState(Switch.IsChecked);

        public void Toggle()
        {
            if (!IsEnabled()) throw new ElementNotEnabledException();
            Switch.IsChecked = !Switch.IsChecked;
        }

        public override object? GetPattern(PatternInterface patternInterface)
            => patternInterface == PatternInterface.Toggle ? this : base.GetPattern(patternInterface);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

        protected override string GetClassNameCore() => nameof(ToggleSwitch);

        internal void RaiseToggled(bool oldValue, bool newValue)
            => RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty, ToState(oldValue), ToState(newValue));

        private static ToggleState ToState(bool isChecked) => isChecked ? ToggleState.On : ToggleState.Off;
    }
}
