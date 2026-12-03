using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DesktopSearch;

internal enum SpotlightSkillMode
{
    None,
    Translate,
    Calculator
}

internal sealed record SpotlightSystemCommand(
    string Id,
    string SlashName,
    string Title,
    string Subtitle,
    string Keywords,
    Action Execute,
    SpotlightSkillMode InputSkill = SpotlightSkillMode.None)
{
    public string BadgeText => InputSkill != SpotlightSkillMode.None ? "技能" : "命令";
}

// Spotlight 智能扩展引擎：
// 1. 实时科学计算器（支持 = 表达式 或直接输入四则/括号/幂/sqrt/sin/cos/log/百分比）
// 2. 快捷翻译（tr / fy / 翻译 前缀直连极速无思考翻译通道）
// 3. 系统快捷命令（> 前缀执行锁屏、清空回收站、截图、录屏、剪贴板、重启资源管理器等）
internal static class SpotlightCommandEngine
{
    public static bool TryEvaluateMath(string rawQuery, out string expressionDisplay, out string formattedResult, out string copyValue)
    {
        expressionDisplay = "";
        formattedResult = "";
        copyValue = "";
        if (string.IsNullOrWhiteSpace(rawQuery))
            return false;

        var trimmed = rawQuery.Trim();
        var explicitEquals = trimmed.StartsWith('=');
        var expr = explicitEquals ? trimmed[1..].Trim() : trimmed;
        if (expr.Length == 0)
            return false;

        // 非显式 "=" 前缀时，必须包含运算符或函数调用（避免把纯文件名 "2026" 误判成算式）
        if (!explicitEquals)
        {
            var hasOperator = expr.IndexOfAny(['+', '-', '*', '/', '×', '÷', '^', '%']) >= 0;
            var hasFunc = expr.Contains('(') && expr.Contains(')');
            if (!hasOperator && !hasFunc)
                return false;
            // 不能含中文或路径分隔符
            foreach (var ch in expr)
            {
                if (ch > 127 && ch is not ('×' or '÷' or '（' or '）'))
                    return false;
                if (ch is '\\' or ':')
                    return false;
            }
        }

        expr = expr.Replace('×', '*').Replace('÷', '/').Replace('（', '(').Replace('）', ')').Replace(" ", "");
        var parser = new MathParser(expr);
        if (!parser.TryParse(out var value) || double.IsNaN(value) || double.IsInfinity(value))
            return false;

        var rounded = Math.Abs(value - Math.Round(value)) < 1e-10
            ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture)
            : Math.Round(value, 10).ToString("0.##########", CultureInfo.InvariantCulture);

        var pretty = Math.Abs(value - Math.Round(value)) < 1e-10 && Math.Abs(value) >= 1000 && Math.Abs(value) < 1e15
            ? Math.Round(value).ToString("N0", CultureInfo.InvariantCulture)
            : rounded;

        expressionDisplay = expr;
        formattedResult = pretty;
        copyValue = rounded;
        return true;
    }

    public static bool TryParseTranslateQuery(string rawQuery, out string textToTranslate)
    {
        textToTranslate = "";
        if (string.IsNullOrWhiteSpace(rawQuery))
            return false;
        var t = rawQuery.Trim();
        string[] prefixes = ["tr ", "fy ", "翻译 ", "翻译：", "翻译:"];
        foreach (var prefix in prefixes)
        {
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var body = t[prefix.Length..].Trim();
                if (body.Length > 0)
                {
                    textToTranslate = body;
                    return true;
                }
            }
        }
        return false;
    }

    public static bool IsSlashMode(string rawQuery, out string filter)
    {
        filter = "";
        if (string.IsNullOrWhiteSpace(rawQuery))
            return false;
        var t = rawQuery.TrimStart();
        if (t.StartsWith('/') || t.StartsWith('／') || t.StartsWith('>') || t.StartsWith('》'))
        {
            filter = t[1..].Trim();
            return true;
        }
        return false;
    }

    public static List<SpotlightSystemCommand> BuildSystemCommands(
        Action startScreenshot,
        Action toggleRecording,
        Action openClipboard,
        Action openScreenshotHistory,
        Action checkUpdates)
    {
        return
        [
            new("translate", "/ 翻译", "极速翻译", "中英自动互译（无思考极速通道 · 回车复制译文）", "fanyi translate tr fy 翻译", () => { }, SpotlightSkillMode.Translate),
            new("calc", "/ 计算", "实时科学计算器", "支持四则运算、括号、幂运算与 sqrt/sin/cos/log", "jisuan calc math = 计算", () => { }, SpotlightSkillMode.Calculator),
            new("screenshot", "/ 截图", "智能截图 (Alt+A)", "框选截图、标注、贴图、长截图、OCR 与原地翻译", "jietu screenshot jt 截图", startScreenshot),
            new("record", "/ 录屏", "开始 / 停止录屏", "全屏/框选录制，支持暂停、点击特效与 MP4/GIF 导出", "luping record gif lp 录屏", toggleRecording),
            new("clipboard", "/ 剪贴板", "剪贴板历史 (Alt+V)", "搜索、置顶与一键回填粘贴历史复制内容", "jiantieban clipboard jtb 剪贴板", openClipboard),
            new("shothistory", "/ 截图历史", "截图历史记录", "查看最近 15 张自动保存的截图记录", "jietulishi history 截图历史", openScreenshotHistory),
            new("update", "/ 检查更新", "检查软件更新", "检测 DesktopQuery 新版本并无痛覆盖升级", "gengxin update gx 更新", checkUpdates),
            new("lock", "/ 锁屏", "锁定电脑", "立即锁定 Windows 屏幕", "suoping lock sp 锁屏", () => LockWorkStation()),
            new("recycle", "/ 清空回收站", "清空回收站", "打开系统确认后清空所有驱动器的回收站文件", "huishouzhan recycle qk 清空回收站", () =>
            {
                SHEmptyRecycleBin(IntPtr.Zero, null, 0u);
            }),
            new("taskmgr", "/ 任务管理器", "打开任务管理器", "启动 Windows 任务管理器 (Taskmgr)", "renwuguanliqi taskmgr rw 任务管理器", () => LaunchShell("taskmgr.exe")),
            new("control", "/ 控制面板", "打开控制面板", "启动经典 Windows 控制面板", "kongzhimianban control kz 控制面板", () => LaunchShell("control.exe")),
            new("settings", "/ 系统设置", "打开 Windows 设置", "启动 ms-settings 系统设置", "shezhi settings sz 设置", () => LaunchShell("ms-settings:")),
            new("explorer", "/ 重启资源管理器", "重启资源管理器", "修复任务栏卡死或桌面图标刷新异常", "chongqi explorer zy 重启资源管理器", RestartExplorer)
        ];
    }

    public static List<SpotlightSystemCommand> FilterCommands(IReadOnlyList<SpotlightSystemCommand> commands, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return [.. commands];
        var q = filter.Trim();
        return commands.Where(c =>
            c.SlashName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            ChinesePinyin.TryMatch(c.Title, q, out _, out _)).ToList();
    }

    private static void LaunchShell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch { }
    }

    private static void RestartExplorer()
    {
        _ = Task.Run(() =>
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("explorer"))
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(1000);
                    }
                    catch { }
                    finally { p.Dispose(); }
                }

                var relaunched = false;
                for (var i = 0; i < 10; i++)
                {
                    Thread.Sleep(100);
                    var running = Process.GetProcessesByName("explorer");
                    relaunched = running.Length > 0;
                    foreach (var p in running)
                        p.Dispose();
                    if (relaunched)
                        break;
                }

                if (!relaunched)
                    Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true })?.Dispose();
            }
            catch { }
        });
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    // 零依赖递归下降数学表达式求值器
    private sealed class MathParser(string input)
    {
        private int pos;

        public bool TryParse(out double result)
        {
            result = 0;
            try
            {
                result = ParseExpression();
                return pos == input.Length;
            }
            catch
            {
                return false;
            }
        }

        private double ParseExpression()
        {
            var left = ParseTerm();
            while (pos < input.Length)
            {
                var c = input[pos];
                if (c == '+') { pos++; left += ParseTerm(); }
                else if (c == '-') { pos++; left -= ParseTerm(); }
                else break;
            }
            return left;
        }

        private double ParseTerm()
        {
            var left = ParsePower();
            while (pos < input.Length)
            {
                var c = input[pos];
                if (c == '*') { pos++; left *= ParsePower(); }
                else if (c == '/')
                {
                    pos++;
                    var r = ParsePower();
                    if (Math.Abs(r) < 1e-15) throw new DivideByZeroException();
                    left /= r;
                }
                else break;
            }
            return left;
        }

        private double ParsePower()
        {
            var left = ParseUnary();
            if (pos < input.Length && input[pos] == '^')
            {
                pos++;
                var right = ParsePower();
                return Math.Pow(left, right);
            }
            return left;
        }

        private double ParseUnary()
        {
            if (pos < input.Length && input[pos] == '+') { pos++; return ParseUnary(); }
            if (pos < input.Length && input[pos] == '-') { pos++; return -ParseUnary(); }
            var val = ParsePrimary();
            while (pos < input.Length && input[pos] == '%')
            {
                pos++;
                val /= 100.0;
            }
            return val;
        }

        private double ParsePrimary()
        {
            if (pos >= input.Length)
                throw new FormatException();

            if (input[pos] == '(')
            {
                pos++;
                var val = ParseExpression();
                if (pos >= input.Length || input[pos] != ')')
                    throw new FormatException();
                pos++;
                return val;
            }

            if (char.IsLetter(input[pos]))
            {
                var start = pos;
                while (pos < input.Length && char.IsLetter(input[pos]))
                    pos++;
                var ident = input[start..pos].ToLowerInvariant();
                if (ident == "pi") return Math.PI;
                if (ident == "e") return Math.E;
                if (pos >= input.Length || input[pos] != '(')
                    throw new FormatException();
                pos++;
                var arg = ParseExpression();
                if (pos >= input.Length || input[pos] != ')')
                    throw new FormatException();
                pos++;
                return ident switch
                {
                    "sqrt" => Math.Sqrt(arg),
                    "abs" => Math.Abs(arg),
                    "sin" => Math.Sin(arg),
                    "cos" => Math.Cos(arg),
                    "tan" => Math.Tan(arg),
                    "log" => Math.Log10(arg),
                    "ln" => Math.Log(arg),
                    "round" => Math.Round(arg),
                    "floor" => Math.Floor(arg),
                    "ceil" => Math.Ceiling(arg),
                    _ => throw new FormatException()
                };
            }

            var numStart = pos;
            var hasDot = false;
            while (pos < input.Length && (char.IsDigit(input[pos]) || (!hasDot && input[pos] == '.')))
            {
                if (input[pos] == '.') hasDot = true;
                pos++;
            }
            if (pos == numStart)
                throw new FormatException();
            return double.Parse(input[numStart..pos], CultureInfo.InvariantCulture);
        }
    }
}
