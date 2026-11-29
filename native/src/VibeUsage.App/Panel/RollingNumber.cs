using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace VibeUsage.App.Panel;

internal static class RollingNumber
{
    private sealed record Glyph(char Text, Run Style, double X);

    // Read advances from the two fully formatted lines, including the smaller
    // currency, decimal runs and spaces. Both layouts share the same baseline.
    private static Dictionary<(char, int), Glyph> Glyphs(TextBlock line)
    {
        var runs = line.Inlines.Cast<Run>().ToArray();
        var places = NumberRoll.Places(string.Concat(runs.Select(r => r.Text)));
        var glyphs = new Dictionary<(char, int), Glyph>();
        int index = 0;
        foreach (var run in runs)
        {
            for (int i = 0; i < run.Text.Length; i++, index++)
            {
                if (run.Text[i] == ' ') continue;
                var pointer = run.ContentStart.GetPositionAtOffset(i, LogicalDirection.Forward);
                glyphs.Add(places[index], new(run.Text[i], run, pointer.GetCharacterRect(LogicalDirection.Forward).X));
            }
        }
        return glyphs;
    }

    public static Grid AtBaseline(TextBlock number, NumberRoll? roll, Func<string, TextBlock> format,
        double baseline, double width, double height)
    {
        var final = Theme.AtBaseline(number, baseline);
        if (roll == null) return final;
        var old = format(roll.From);
        var oldLine = Theme.AtBaseline(old, baseline);
        oldLine.Opacity = 0;
        var host = new Grid { Width = width, Height = height, IsHitTestVisible = false };
        host.Children.Add(oldLine);
        host.Children.Add(final);
        var ink = new Canvas { Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) } };
        AutomationProperties.SetAccessibilityView(ink, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(oldLine, AccessibilityView.Raw);
        host.Children.Add(ink);
        var story = new Storyboard();
        host.Loaded += Start;
        host.Unloaded += (_, _) => story.Stop();

        void Finish()
        {
            final.Opacity = 1;
            host.Children.Remove(oldLine);
            host.Children.Remove(ink);
        }

        void Start(object sender, RoutedEventArgs args)
        {
            host.Loaded -= Start;
            long elapsed = Environment.TickCount64 - roll.Started;
            if (elapsed >= NumberRoll.DurationMs) { Finish(); return; }
            var before = Glyphs(old);
            var after = Glyphs(number);
            double travel = roll.Increasing ? height : -height;
            foreach (var (key, next) in after)
            {
                if (before.Remove(key, out var prior))
                {
                    if (prior.Text == next.Text)
                    {
                        Draw(next, prior.X, next.X, 0, 0);
                        continue;
                    }
                    Draw(prior, prior.X, next.X, 0, -travel);
                    Draw(next, prior.X, next.X, travel, 0);
                }
                else Draw(next, next.X, next.X, travel, 0);
            }
            foreach (var prior in before.Values) Draw(prior, prior.X, prior.X, 0, -travel);
            final.Opacity = 0;
            story.Completed += (_, _) => Finish();
            story.Begin();
            story.Seek(TimeSpan.FromMilliseconds(elapsed));
        }

        void Draw(Glyph glyph, double fromX, double toX, double fromY, double toY)
        {
            var run = glyph.Style;
            var letter = Theme.Block(new Run { Text = glyph.Text.ToString(), FontSize = run.FontSize,
                FontFamily = run.FontFamily, FontWeight = run.FontWeight, CharacterSpacing = run.CharacterSpacing,
                Foreground = run.Foreground });
            letter.Foreground = number.Foreground;
            var box = Theme.AtBaseline(letter, baseline);
            Canvas.SetLeft(box, toX);
            ink.Children.Add(box);
            if (fromX == toX && fromY == toY) return;
            var move = new TranslateTransform();
            box.RenderTransform = move;
            Animate(move, "X", fromX - toX, 0);
            Animate(move, "Y", fromY, toY);
        }

        void Animate(TranslateTransform move, string axis, double from, double to)
        {
            if (from == to) return;
            var animation = new DoubleAnimationUsingKeyFrames();
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = from });
            animation.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(NumberRoll.DurationMs), Value = to,
                KeySpline = new KeySpline { ControlPoint1 = new Point(.42, 0), ControlPoint2 = new Point(.58, 1) },
            });
            Storyboard.SetTarget(animation, move);
            Storyboard.SetTargetProperty(animation, axis);
            story.Children.Add(animation);
        }
        return host;
    }
}
