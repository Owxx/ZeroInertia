using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SystemOptimizer.Components;

namespace SystemOptimizer.Tests;

[TestClass]
public class ThemeContrastTests
{
    private static readonly XNamespace WpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    // Matches hex colors like #RGB, #ARGB, #RRGGBB, #AARRGGBB inside attribute values or element content
    private static readonly Regex HexColorRegex = new(
        @"(?<![0-9A-Fa-f])#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{4}|[0-9A-Fa-f]{3})(?![0-9A-Fa-f])",
        RegexOptions.Compiled);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ZeroInertia.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        Assert.Fail("Could not locate repository root (ZeroInertia.sln) from test output directory.");
        return string.Empty;
    }

    private static Dictionary<string, (byte A, byte R, byte G, byte B)> LoadBrushTokens(string xamlPath)
    {
        Assert.IsTrue(File.Exists(xamlPath), $"Theme token file not found: {xamlPath}");
        var doc = XDocument.Load(xamlPath);
        var result = new Dictionary<string, (byte A, byte R, byte G, byte B)>(StringComparer.Ordinal);

        foreach (var element in doc.Descendants(WpfNs + "SolidColorBrush"))
        {
            string? key = element.Attribute(XamlNs + "Key")?.Value;
            string? colorText = element.Attribute("Color")?.Value;
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(colorText))
            {
                result[key] = ParseHexColor(colorText);
            }
        }

        return result;
    }

    private static (byte A, byte R, byte G, byte B) ParseHexColor(string hex)
    {
        string s = hex.Trim();
        Assert.IsTrue(s.StartsWith('#'), $"Expected hex color starting with '#', got '{hex}'.");
        string digits = s[1..];

        return digits.Length switch
        {
            3 => (255,
                Convert.ToByte(new string(digits[0], 2), 16),
                Convert.ToByte(new string(digits[1], 2), 16),
                Convert.ToByte(new string(digits[2], 2), 16)),
            4 => (
                Convert.ToByte(new string(digits[0], 2), 16),
                Convert.ToByte(new string(digits[1], 2), 16),
                Convert.ToByte(new string(digits[2], 2), 16),
                Convert.ToByte(new string(digits[3], 2), 16)),
            6 => (255,
                byte.Parse(digits[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(digits[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(digits[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture)),
            8 => (
                byte.Parse(digits[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(digits[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(digits[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(digits[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture)),
            _ => throw new FormatException($"Unsupported hex color format '{hex}'.")
        };
    }

    private static double RelativeLuminance((byte A, byte R, byte G, byte B) color)
    {
        static double Linearize(byte channel)
        {
            double sRgb = channel / 255.0;
            return sRgb <= 0.04045
                ? sRgb / 12.92
                : Math.Pow((sRgb + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linearize(color.R))
             + (0.7152 * Linearize(color.G))
             + (0.0722 * Linearize(color.B));
    }

    private static double ContrastRatio((byte A, byte R, byte G, byte B) fg, (byte A, byte R, byte G, byte B) bg)
    {
        double l1 = RelativeLuminance(fg);
        double l2 = RelativeLuminance(bg);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    [TestMethod]
    public void DefaultThemeTokens_MeetWcag21AaContrastAndVisualHierarchy()
    {
        string tokensPath = Path.Combine(FindRepoRoot(), "SystemOptimizer", "Theme", "Tokens.xaml");
        var tokens = LoadBrushTokens(tokensPath);

        string[] backgrounds = ["BgPrimary", "BgSecondary", "BgTertiary"];
        string[] textKeys = ["TextPrimary", "TextSecondary", "TextTertiary"];

        foreach (string bgKey in backgrounds)
        {
            Assert.IsTrue(tokens.ContainsKey(bgKey), $"Missing token '{bgKey}' in Tokens.xaml.");
            var bg = tokens[bgKey];

            foreach (string fgKey in textKeys)
            {
                Assert.IsTrue(tokens.ContainsKey(fgKey), $"Missing token '{fgKey}' in Tokens.xaml.");
                double ratio = ContrastRatio(tokens[fgKey], bg);
                Assert.IsTrue(ratio >= 4.5,
                    $"Default theme WCAG AA violation: {fgKey} on {bgKey} has contrast {ratio:F2}:1 (required >= 4.5:1).");
            }

            // Optical hierarchy must be strictly ordered: TextPrimary > TextSecondary > TextTertiary
            double rPrimary = ContrastRatio(tokens["TextPrimary"], bg);
            double rSecondary = ContrastRatio(tokens["TextSecondary"], bg);
            double rTertiary = ContrastRatio(tokens["TextTertiary"], bg);
            Assert.IsTrue(rPrimary > rSecondary && rSecondary > rTertiary,
                $"Default theme text hierarchy on {bgKey} must satisfy Primary ({rPrimary:F2}) > Secondary ({rSecondary:F2}) > Tertiary ({rTertiary:F2}).");
        }

        double onAccentRatio = ContrastRatio(tokens["TextOnAccent"], tokens["AccentPrimary"]);
        Assert.IsTrue(onAccentRatio >= 4.5,
            $"Default theme WCAG AA violation: TextOnAccent on AccentPrimary has contrast {onAccentRatio:F2}:1 (required >= 4.5:1).");

        foreach (string borderBg in new[] { "BgInput", "BgSecondary" })
        {
            double borderRatio = ContrastRatio(tokens["BorderActive"], tokens[borderBg]);
            Assert.IsTrue(borderRatio >= 3.0,
                $"Default theme WCAG 1.4.11 violation: BorderActive on {borderBg} has contrast {borderRatio:F2}:1 (required >= 3.0:1).");
        }
    }

    [TestMethod]
    public void HighContrastThemeTokens_MeetWcag21AaaTextAndBorderContrast()
    {
        string hcPath = Path.Combine(FindRepoRoot(), "SystemOptimizer", "Theme", "HighContrast.xaml");
        var tokens = LoadBrushTokens(hcPath);

        string[] backgrounds = ["BgPrimary", "BgSecondary", "BgTertiary"];
        foreach (string bgKey in backgrounds)
        {
            Assert.IsTrue(tokens.ContainsKey(bgKey), $"Missing token '{bgKey}' in HighContrast.xaml.");
            var bg = tokens[bgKey];

            foreach (string aaaText in new[] { "TextPrimary", "TextSecondary" })
            {
                double ratio = ContrastRatio(tokens[aaaText], bg);
                Assert.IsTrue(ratio >= 7.0,
                    $"HighContrast WCAG AAA violation: {aaaText} on {bgKey} has contrast {ratio:F2}:1 (required >= 7.0:1).");
            }

            double tertiaryRatio = ContrastRatio(tokens["TextTertiary"], bg);
            Assert.IsTrue(tertiaryRatio >= 4.5,
                $"HighContrast WCAG AA violation: TextTertiary on {bgKey} has contrast {tertiaryRatio:F2}:1 (required >= 4.5:1).");
        }

        double onAccentRatio = ContrastRatio(tokens["TextOnAccent"], tokens["AccentPrimary"]);
        Assert.IsTrue(onAccentRatio >= 7.0,
            $"HighContrast WCAG AAA violation: TextOnAccent on AccentPrimary has contrast {onAccentRatio:F2}:1 (required >= 7.0:1).");

        foreach (string borderBg in new[] { "BgInput", "BgSecondary" })
        {
            double borderRatio = ContrastRatio(tokens["BorderActive"], tokens[borderBg]);
            Assert.IsTrue(borderRatio >= 3.0,
                $"HighContrast WCAG 1.4.11 violation: BorderActive on {borderBg} has contrast {borderRatio:F2}:1 (required >= 3.0:1).");
        }
    }

    [TestMethod]
    public void ViewsComponentsAndMainWindow_ContainZeroHardcodedHexColors()
    {
        string appRoot = Path.Combine(FindRepoRoot(), "SystemOptimizer");
        var xamlFiles = new List<string>
        {
            Path.Combine(appRoot, "MainWindow.xaml")
        };
        xamlFiles.AddRange(Directory.GetFiles(Path.Combine(appRoot, "Views"), "*.xaml", SearchOption.AllDirectories));
        xamlFiles.AddRange(Directory.GetFiles(Path.Combine(appRoot, "Components"), "*.xaml", SearchOption.AllDirectories));

        Assert.IsTrue(xamlFiles.Count >= 10, $"Expected MainWindow + Views + Components XAML files, found {xamlFiles.Count}.");

        var violations = new List<string>();
        foreach (string file in xamlFiles)
        {
            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (var element in doc.Descendants())
            {
                foreach (var attr in element.Attributes())
                {
                    var match = HexColorRegex.Match(attr.Value);
                    if (match.Success)
                    {
                        var lineInfo = (System.Xml.IXmlLineInfo)attr;
                        string rel = Path.GetRelativePath(appRoot, file);
                        violations.Add($"{rel}:{lineInfo.LineNumber} {element.Name.LocalName}.{attr.Name.LocalName}=\"{attr.Value}\" ({match.Value})");
                    }
                }

                if (!element.HasElements && !string.IsNullOrWhiteSpace(element.Value))
                {
                    var match = HexColorRegex.Match(element.Value);
                    if (match.Success)
                    {
                        var lineInfo = (System.Xml.IXmlLineInfo)element;
                        string rel = Path.GetRelativePath(appRoot, file);
                        violations.Add($"{rel}:{lineInfo.LineNumber} <{element.Name.LocalName}>{element.Value}</{element.Name.LocalName}> ({match.Value})");
                    }
                }
            }
        }

        Assert.AreEqual(0, violations.Count,
            "Hardcoded #hex colors found outside Theme/:\n" + string.Join("\n", violations));
    }

    [TestMethod]
    public void ReducedMotionAndOsHighContrastHelpers_RespectSystemAccessibilityPreferences()
    {
        // Reduced motion: animations must be suppressed whenever Windows ClientAreaAnimation is disabled
        Assert.IsFalse(ToggleSwitch.ShouldAnimate(animateRequested: true, clientAreaAnimation: false));
        Assert.IsFalse(ToggleSwitch.ShouldAnimate(animateRequested: false, clientAreaAnimation: true));
        Assert.IsTrue(ToggleSwitch.ShouldAnimate(animateRequested: true, clientAreaAnimation: true));

        // First-load OS High Contrast detection: honor OS HighContrast only when no saved user preference exists
        Assert.IsTrue(App.ResolveInitialHighContrast(savedHighContrast: false, hasSavedSettings: false, osHighContrast: true));
        Assert.IsFalse(App.ResolveInitialHighContrast(savedHighContrast: false, hasSavedSettings: false, osHighContrast: false));
        Assert.IsFalse(App.ResolveInitialHighContrast(savedHighContrast: false, hasSavedSettings: true, osHighContrast: true),
            "Explicit user preference (HighContrast=false in settings.json) must not be overridden.");
        Assert.IsTrue(App.ResolveInitialHighContrast(savedHighContrast: true, hasSavedSettings: true, osHighContrast: false));
    }
}
