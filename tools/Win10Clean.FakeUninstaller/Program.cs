using Microsoft.Win32;

// 只用于界面自测的“假卸载程序”。真实程序自带卸载向导，这里用一个几秒钟就退出的控制台程序
// 模拟它：删掉自己的卸载登记，留下安装目录，这样就能验证“等待卸载完成 + 检查残留”的流程。
//   Win10Clean.FakeUninstaller <HKCU|HKLM>\Software\...\Uninstall\<子键>
if (args.Length < 1)
{
    Console.Error.WriteLine("用法：Win10Clean.FakeUninstaller <卸载登记路径>");
    return 2;
}

var registryPath = args[0];
var separator = registryPath.IndexOf('\\');
if (separator <= 0)
{
    Console.Error.WriteLine("卸载登记路径无效。");
    return 2;
}

var hiveName = registryPath[..separator];
var subKey = registryPath[(separator + 1)..];
var hive = string.Equals(hiveName, "HKCU", StringComparison.OrdinalIgnoreCase)
    ? Registry.CurrentUser
    : string.Equals(hiveName, "HKLM", StringComparison.OrdinalIgnoreCase)
        ? Registry.LocalMachine
        : null;

const string UninstallMarker = @"\Uninstall\";
var markerIndex = subKey.LastIndexOf(UninstallMarker, StringComparison.OrdinalIgnoreCase);
if (hive is null || markerIndex < 0)
{
    Console.Error.WriteLine("只接受 HKCU 或 HKLM 下 Uninstall 键里的一个子键。");
    return 2;
}

var parentPath = subKey[..(markerIndex + UninstallMarker.Length - 1)];
var leaf = subKey[(markerIndex + UninstallMarker.Length)..];
if (leaf.Length == 0 || leaf.Contains('\\', StringComparison.Ordinal))
{
    Console.Error.WriteLine("卸载登记的子键无效。");
    return 2;
}

// 模拟卸载向导干活：先等一会儿，再删掉自己的登记。
Console.WriteLine("假卸载程序：正在卸载…");
Thread.Sleep(TimeSpan.FromSeconds(2));

using (var parent = hive.OpenSubKey(parentPath, writable: true))
{
    parent?.DeleteSubKeyTree(leaf, throwOnMissingSubKey: false);
}

Console.WriteLine("假卸载程序：卸载登记已删除，安装目录留给主程序去检查。");
return 0;
