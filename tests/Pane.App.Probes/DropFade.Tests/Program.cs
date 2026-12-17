using Pane.Views;

static void Expect(string name, string expected, params (double Time, double Level)[] frames)
{
    string result;
    try
    {
        var fade = DropFade.Check(frames);
        result = (fade.Inconclusive ? "INCONCLUSIVE " : "PASS ") + fade.Evidence;
    }
    catch (InvalidOperationException error) { result = "FAIL " + error.Message; }
    if (!result.StartsWith(expected, StringComparison.Ordinal) || !result.Contains("ms:亮度"))
        throw new Exception($"{name} 预期 {expected}，实际 {result}");
    Console.WriteLine($"PASS {name} {result}");
}

const string pass = "PASS 选中框 15%";
const string missing = "INCONCLUSIVE";
Expect("平滑", pass, (17,0), (32,1), (48,7), (65,16), (81,20), (120,21));
Expect("反向亮度", pass, (17,50), (32,49), (48,43), (65,34), (81,30), (120,29));
// 两个首次过线样本只差 16 ms，仍有实测中间亮度，插值后超过 20 ms。
Expect("漏采 48 ms 仍有中间样本", pass, (17,0), (32,1), (65,21), (81,26), (97,29), (129,30));
Expect("漏采 48 ms 缺中间样本", missing, (17,0), (32,1), (65,21), (81,21), (120,21));
Expect("过长间隔", missing, (17,0), (32,1), (82,12), (98,20), (120,21));
Expect("提前断流", missing, (17,0), (32,0));
Expect("一帧跳变", "FAIL 选中框一帧跳变", (17,0), (32,1), (48,21), (120,21));
Expect("闪动后跳变", "FAIL 选中框一帧跳变", (17,0), (32,5), (48,0), (65,21), (120,21));
Expect("过快", "FAIL 选中框 15%", (17,0), (25,9), (33,21), (120,21));
Expect("未出现", "FAIL 选中框未出现", (17,0), (32,0), (65,1), (120,0));
Expect("末帧回落", "FAIL 选中框淡入后回落", (17,0), (32,6), (49,14), (65,21), (120,18));
Expect("短暂回落", "FAIL 选中框淡入后回落", (17,0), (32,6), (49,14), (65,21), (81,12), (120,21));

// press 实测拼图：交接前两条各 7×24 像素，左条被浮动图标盖住，右条全黑。
// 交接后两条亮度一致。用同一组分区数据复现原来的双侧误报，再验证按来向选区。
static double Sample(string kind, double travelX, double left, double right) =>
    DropFade.Strips(kind, travelX).Average(s => s switch
    {
        { Right: <= -10 } => left,
        { Left: >= 62 } => right,
        _ => throw new Exception("取样条进入图标或色标区域")
    });

const double covered = 150.668650793651;
var both = Sample("reorder", 60, covered, 0);
var clear = Sample("press", 60, covered, 0);
if (Math.Round(both, 2) != 75.33 || clear != 0 || Sample("press", -60, 4, covered) != 4)
    throw new Exception("按飞行方向选择取样条失败");
Expect("原双侧基线复现", "FAIL 选中框淡入后回落", (-6.36,both), (24,0), (55.63,21), (71.19,26), (101.79,30), (117.44,31), (132.52,31));
Expect("press 中途落定", pass, (-6.36,clear), (24,0), (55.63,21), (71.19,26), (101.79,30), (117.44,31), (132.52,31));
Expect("press 真回落", "FAIL 选中框淡入后回落", (-6.36,clear), (24,0), (55.63,21), (71.19,26), (101.79,30), (117.44,31), (132.52,16));
Expect("press 交接即跳变", "FAIL 选中框一帧跳变", (-6.36,clear), (9.64,31), (55.63,31), (132.52,31));
Expect("press 未出现", "FAIL 选中框未出现", (-6.36,clear), (24,0), (55.63,0), (71.19,0), (101.79,0), (132.52,0));
