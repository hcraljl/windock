using System.IO;
using Microsoft.Win32;

namespace SuperDock;

/// <summary>
/// 桌面右键菜单快捷入口：一键整理桌面（按类型分类面板视图）/ 一键还原桌面（收起面板恢复桌面）。
/// 菜单项只在设置开启"桌面整理"时注册；点击后通过单实例信号通知正在运行的 dock 打开面板。
/// </summary>
internal static class DeskTidy
{
    const string MenuBase = @"Software\Classes\Directory\Background\shell";
    const string OrganizeKey = MenuBase + @"\SuperDockDeskOrganize";
    const string RestoreKey = MenuBase + @"\SuperDockDeskRestore";

    static readonly string PendingFile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SuperDock","desk-command.txt");
    /// <summary>把 /deskorganize 等动作交给已经运行的 Dock 实例。</summary>
    public static void WritePendingAction(string action)
    {
        try{Directory.CreateDirectory(Path.GetDirectoryName(PendingFile)!);File.WriteAllText(PendingFile,action);}catch{ }
    }
    public static string? TakePendingAction()
    {
        try{if(!File.Exists(PendingFile))return null;var text=File.ReadAllText(PendingFile).Trim();File.Delete(PendingFile);return text is "organize" or "restore"?text:null;}catch{return null;}
    }
    /// <summary>从命令行参数解析整理动作，null 表示普通启动。</summary>
    public static string? ParseAction(string[] args)
    {
        foreach (var arg in args)
        {
            if (arg.Equals("/deskorganize", StringComparison.OrdinalIgnoreCase)) return "organize";
            if (arg.Equals("/deskrestore", StringComparison.OrdinalIgnoreCase)) return "restore";
        }
        return null;
    }

    /// <summary>注册（或注销）桌面右键菜单项，幂等。</summary>
    public static void Register(bool enabled)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        try
        {
            if (!enabled)
            {
                Registry.CurrentUser.DeleteSubKeyTree(OrganizeKey, false);
                Registry.CurrentUser.DeleteSubKeyTree(RestoreKey, false);
                return;
            }
            Upsert(OrganizeKey, "一键整理桌面", "/deskorganize", exe);
            Upsert(RestoreKey, "一键还原桌面", "/deskrestore", exe);
        }
        catch (Exception ex)
        {
            ActivityStore.Write("桌面菜单注册失败", message: ex.Message, error: ex);
        }
    }

    static void Upsert(string keyPath, string label, string arg, string exe)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath);
        if (key is null) throw new IOException("无法写入注册表 " + keyPath);
        // 显示名：Explorer 读取 MUIVerb（带资源限定时用 MUI 指向默认值）
        key.SetValue("MUIVerb", label, RegistryValueKind.String);
        key.SetValue(null, label, RegistryValueKind.String);
        key.SetValue("Icon", exe, RegistryValueKind.String);
        using var command = key.CreateSubKey("command");
        command!.SetValue(null, $"\"{exe}\" {arg}", RegistryValueKind.String);
    }
}
