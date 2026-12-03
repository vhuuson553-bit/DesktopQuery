using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DesktopSearch;

// 顶栏液态粘连导航滑块（GooeyNav）：
// 主滑块弹簧（stiffness=300, damping=24）+ 拖尾液滴弹簧（stiffness=90, damping=14）+ 速度拉伸（scaleX / scaleY）
// 并在两者分离时实时绘制凹弧贝塞尔液态融合颈，形成清晰锐利的 120fps 粘连融合效果，静止后自动休眠 0% 占用。
internal sealed class GooeyNavTrack : Canvas
{
    private const double MainStiffness = 300.0;
    private const double MainDamping = 24.0;
    private const double TailStiffness = 90.0;
    private const double TailDamping = 14.0;
    private const double PillHeight = 28.0;
    private const double PillRadius = 14.0;

    private static readonly SolidColorBrush InkFill = CreateFrozenBrush(Color.FromRgb(0x09, 0x09, 0x0B));

    private readonly Path mainPill;
    private readonly Path bridgePath;
    private readonly Path tailBlob;

    private double targetX;
    private double targetW;
    private double x;
    private double vx;
    private double w;
    private double vw;
    private double tailX;
    private double tailVx;

    private bool initialized;
    private bool subscribed;
    private long lastTick;

    public GooeyNavTrack()
    {
        IsHitTestVisible = false;
        Height = PillHeight;

        bridgePath = new Path { Fill = InkFill, IsHitTestVisible = false };
        tailBlob = new Path { Fill = InkFill, IsHitTestVisible = false };
        mainPill = new Path { Fill = InkFill, IsHitTestVisible = false };

        Children.Add(bridgePath);
        Children.Add(tailBlob);
        Children.Add(mainPill);

        Unloaded += (_, _) => Unsubscribe();
    }

    public void HideIndicator()
    {
        Unsubscribe();
        Opacity = 0;
    }

    public void MoveTo(double nextX, double nextW, bool animate)
    {
        targetX = nextX;
        targetW = Math.Max(28, nextW);
        Opacity = 1;

        if (!initialized || !animate || !SystemParameters.ClientAreaAnimation)
        {
            x = targetX;
            w = targetW;
            tailX = targetX + targetW * 0.5;
            vx = vw = tailVx = 0;
            initialized = true;
            Unsubscribe();
            RenderGeometry();
            return;
        }

        Subscribe();
    }

    private void Subscribe()
    {
        if (subscribed)
            return;
        subscribed = true;
        lastTick = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRenderFrame;
    }

    private void Unsubscribe()
    {
        if (!subscribed)
            return;
        subscribed = false;
        CompositionTarget.Rendering -= OnRenderFrame;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var dt = Math.Min((now - lastTick) / (double)Stopwatch.Frequency, 0.032);
        lastTick = now;
        if (dt <= 0)
            return;

        // 主滑块：stiffness=300, damping=24
        StepSpring(ref x, ref vx, targetX, MainStiffness, MainDamping, dt);
        StepSpring(ref w, ref vw, targetW, MainStiffness, MainDamping, dt);

        // 拖尾液滴：stiffness=90, damping=14（追踪主滑块中心，天然滞后形成粘连）
        var mainCenter = x + w * 0.5;
        StepSpring(ref tailX, ref tailVx, mainCenter, TailStiffness, TailDamping, dt);

        RenderGeometry();

        if (Math.Abs(x - targetX) < 0.15 && Math.Abs(vx) < 0.5
            && Math.Abs(w - targetW) < 0.15 && Math.Abs(vw) < 0.5
            && Math.Abs(tailX - mainCenter) < 0.25 && Math.Abs(tailVx) < 0.5)
        {
            x = targetX;
            w = targetW;
            tailX = targetX + targetW * 0.5;
            vx = vw = tailVx = 0;
            RenderGeometry();
            Unsubscribe();
        }
    }

    private void RenderGeometry()
    {
        var speed = Math.Abs(vx);
        // 速度拉伸：scaleX = 1 + min(|v|/900, 0.45)，移动时顺滑拉长
        var stretchX = 1.0 + Math.Min(speed / 900.0, 0.45);
        var drawW = w * stretchX;
        var mainCx = x + w * 0.5;
        var drawLeft = mainCx - drawW * 0.5;
        var cy = PillHeight * 0.5;

        mainPill.Data = new RectangleGeometry(new Rect(drawLeft, 0, drawW, PillHeight), PillRadius, PillRadius);

        // 拖尾液滴：随速度压扁 scaleY = max(0.35, 1 - |v|/2200)
        var tailScaleY = Math.Max(0.38, 1.0 - speed / 2200.0);
        var tailH = 20.0 * tailScaleY;
        var tailW = 28.0;
        var gap = Math.Abs(mainCx - tailX);

        if (gap < 1.0)
        {
            tailBlob.Data = null;
            bridgePath.Data = null;
            return;
        }

        tailBlob.Data = new RectangleGeometry(
            new Rect(tailX - tailW * 0.5, cy - tailH * 0.5, tailW, tailH),
            tailH * 0.5, tailH * 0.5);

        // 液态融合颈（Metaball 凹弧贝塞尔桥）：在主滑块与拖尾液滴之间拉出粘连液丝，距离越大颈部越细
        var maxBridgeGap = Math.Max(drawW * 0.95, 76.0);
        if (gap < maxBridgeGap)
        {
            var dir = mainCx >= tailX ? 1.0 : -1.0;
            var mainAnchorX = mainCx - dir * Math.Min(drawW * 0.36, Math.Max(4.0, drawW * 0.5 - PillRadius * 0.4));
            var tailAnchorX = tailX + dir * Math.Min(tailW * 0.25, 6.0);
            var mainHalfH = PillHeight * 0.44;
            var tailHalfH = tailH * 0.46;
            var midX = (mainAnchorX + tailAnchorX) * 0.5;
            var pinchFactor = Math.Clamp(1.0 - (gap / maxBridgeGap) * 0.72, 0.22, 0.92);
            var neckHalfH = Math.Min(mainHalfH, tailHalfH) * pinchFactor;

            var sg = new StreamGeometry();
            using (var ctx = sg.Open())
            {
                ctx.BeginFigure(new Point(mainAnchorX, cy - mainHalfH), true, true);
                ctx.QuadraticBezierTo(new Point(midX, cy - neckHalfH), new Point(tailAnchorX, cy - tailHalfH), true, true);
                ctx.LineTo(new Point(tailAnchorX, cy + tailHalfH), true, true);
                ctx.QuadraticBezierTo(new Point(midX, cy + neckHalfH), new Point(mainAnchorX, cy + mainHalfH), true, true);
            }
            sg.Freeze();
            bridgePath.Data = sg;
        }
        else
        {
            bridgePath.Data = null;
        }
    }

    private static void StepSpring(ref double value, ref double velocity, double target, double stiffness, double damping, double dt)
    {
        var force = -stiffness * (value - target) - damping * velocity;
        velocity += force * dt;
        value += velocity * dt;
    }

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
