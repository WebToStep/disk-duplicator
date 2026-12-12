using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace DiskDuplicator
{
    /// <summary>
    /// While an update downloads: the update box turns a soft orange and a small star glides along its border, shimmering. Pure WPF: a star
    /// Path on a Canvas laid over the box, moved along the rounded outline by a MatrixAnimationUsingPath; the shimmer is an opacity and a
    /// colour animation. Everything runs at 30 frames a second and stops (and is taken away) as soon as the download ends or fails.
    /// </summary>
    internal sealed class UpdateGlow
    {
        readonly Border box;
        readonly Canvas canvas;
        readonly Brush normalBg, normalLine;
        readonly Path star;
        readonly Ellipse halo;
        readonly MatrixTransform starMove = new MatrixTransform();
        readonly MatrixTransform haloMove = new MatrixTransform();
        SolidColorBrush line;
        bool on;

        static readonly Color Orange = Color.FromRgb(0xF5, 0x9E, 0x0B), Amber = Color.FromRgb(0xFF, 0xC8, 0x57), SoftFill = Color.FromRgb(0x3B, 0x2A, 0x10);

        public UpdateGlow(Border box, Canvas canvas)
        {
            this.box = box; this.canvas = canvas;
            normalBg = box.Background; normalLine = box.BorderBrush;
            star = new Path();
            star.Data = Geometry.Parse("M0,-7 L1.9,-2.4 L6.7,-2.2 L3,0.9 L4.2,5.7 L0,3 L-4.2,5.7 L-3,0.9 L-6.7,-2.2 L-1.9,-2.4 Z");
            star.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0xE0, 0x8A));
            star.Stroke = new SolidColorBrush(Orange); star.StrokeThickness = 0.8;
            star.RenderTransform = starMove;
            halo = new Ellipse(); halo.Width = 22; halo.Height = 22; halo.Margin = new Thickness(-11, -11, 0, 0);
            RadialGradientBrush g = new RadialGradientBrush();
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0xB0, 0xFF, 0xC8, 0x57), 0));
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xF5, 0x9E, 0x0B), 1));
            halo.Fill = g;
            halo.RenderTransform = haloMove;
            star.Margin = new Thickness(0);
            canvas.IsHitTestVisible = false;
            canvas.Children.Add(halo);
            canvas.Children.Add(star);
            canvas.SizeChanged += delegate { if (on) Animate(); };
        }

        public void Start()
        {
            if (on) return;
            on = true;
            line = new SolidColorBrush(Orange);
            box.Background = new SolidColorBrush(SoftFill);
            box.BorderBrush = line;
            ColorAnimation c = new ColorAnimation(Orange, Amber, TimeSpan.FromSeconds(0.9));
            c.AutoReverse = true; c.RepeatBehavior = RepeatBehavior.Forever;
            Timeline.SetDesiredFrameRate(c, 30);
            line.BeginAnimation(SolidColorBrush.ColorProperty, c);
            canvas.Visibility = Visibility.Visible;
            Animate();
        }

        public void Stop()
        {
            if (!on) return;
            on = false;
            if (line != null) line.BeginAnimation(SolidColorBrush.ColorProperty, null);
            starMove.BeginAnimation(MatrixTransform.MatrixProperty, null);
            haloMove.BeginAnimation(MatrixTransform.MatrixProperty, null);
            star.BeginAnimation(UIElement.OpacityProperty, null);
            halo.BeginAnimation(UIElement.OpacityProperty, null);
            canvas.Visibility = Visibility.Collapsed;
            box.Background = normalBg;
            box.BorderBrush = normalLine;
            line = null;
        }

        /// <summary>The outline of the box, a rounded rectangle, as a path for the star to follow.</summary>
        static PathGeometry Outline(double w, double h, double r)
        {
            PathFigure f = new PathFigure();
            f.StartPoint = new Point(r, 0);
            f.IsClosed = true;
            Size rr = new Size(r, r);
            f.Segments.Add(new LineSegment(new Point(w - r, 0), true));
            f.Segments.Add(new ArcSegment(new Point(w, r), rr, 0, false, SweepDirection.Clockwise, true));
            f.Segments.Add(new LineSegment(new Point(w, h - r), true));
            f.Segments.Add(new ArcSegment(new Point(w - r, h), rr, 0, false, SweepDirection.Clockwise, true));
            f.Segments.Add(new LineSegment(new Point(r, h), true));
            f.Segments.Add(new ArcSegment(new Point(0, h - r), rr, 0, false, SweepDirection.Clockwise, true));
            f.Segments.Add(new LineSegment(new Point(0, r), true));
            f.Segments.Add(new ArcSegment(new Point(r, 0), rr, 0, false, SweepDirection.Clockwise, true));
            PathGeometry pg = new PathGeometry();
            pg.Figures.Add(f);
            pg.Freeze();
            return pg;
        }

        void Animate()
        {
            double w = canvas.ActualWidth, h = canvas.ActualHeight;
            if (w < 30 || h < 30) return;
            PathGeometry pg = Outline(w, h, 10);
            double seconds = Math.Max(3, (2 * (w + h)) / 90.0);       // about 90 pixels a second
            foreach (MatrixTransform t in new MatrixTransform[] { starMove, haloMove })
            {
                MatrixAnimationUsingPath a = new MatrixAnimationUsingPath();
                a.PathGeometry = pg;
                a.Duration = TimeSpan.FromSeconds(seconds);
                a.RepeatBehavior = RepeatBehavior.Forever;
                Timeline.SetDesiredFrameRate(a, 30);
                t.BeginAnimation(MatrixTransform.MatrixProperty, a);
            }
            DoubleAnimation shimmer = new DoubleAnimation(0.55, 1, TimeSpan.FromSeconds(0.45));
            shimmer.AutoReverse = true; shimmer.RepeatBehavior = RepeatBehavior.Forever;
            Timeline.SetDesiredFrameRate(shimmer, 30);
            star.BeginAnimation(UIElement.OpacityProperty, shimmer);
            DoubleAnimation pulse = new DoubleAnimation(0.35, 1, TimeSpan.FromSeconds(0.8));
            pulse.AutoReverse = true; pulse.RepeatBehavior = RepeatBehavior.Forever;
            Timeline.SetDesiredFrameRate(pulse, 30);
            halo.BeginAnimation(UIElement.OpacityProperty, pulse);
        }
    }
}
