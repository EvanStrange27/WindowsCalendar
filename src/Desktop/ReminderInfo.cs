namespace WindowsCalendar.Desktop;

internal static class ReminderInfo
{
    internal static string Message(string? code) => code switch
    {
        "missing" => "未找到这个地区的已存登录。可以直接登录 Apple 账户。",
        "version" => "需要 64 位 Python 3.12 和 PyiCloud 2026.12.4。请按下方安装说明准备组件。",
        "storage" => "无法核对或保存本机加密连接。请检查当前 Windows 用户、目录权限和磁盘空间。",
        "expired" or "challenge" => "需要重新登录 Apple 账户。请使用账户密码并在受信任设备验证。",
        "region" => "登录地区与账户不一致。请核对所选地区。",
        "identity" => "该地区已有另一个账户。请先核对，若要更换账户请忘记原连接。",
        "terms" => "请在 Apple 设备或 iCloud 网站查看并接受最新条款后再试。",
        "locked" => "Apple 账户已锁定。请先通过 Apple 恢复访问。",
        "consent" => "请在受信任设备上允许此次 iCloud 网页访问后重新读取。",
        "code" => "未通过双重认证。请重新登录并输入最新的六位验证码。",
        "blocked" => "Apple 返回的服务地址与当前连接不符。已停止请求，请核对地区并重新登录。",
        "network" or "cloud" or "service" => "暂时无法访问 iCloud。请检查网络后重新读取。",
        "busy" => "正在读取或保存，请稍后再试。",
        "zone" or "legacy" => "未能确认个人提醒事项服务。请在 Apple 设备上核对 iCloud 提醒事项设置。",
        "davPassword" => "无法用 App 专用密码访问旧版提醒事项。请重新导入或输入同一账户的 App 专用密码。",
        "davList" => "未找到与此账户匹配的私人 CalDAV 提醒清单。请核对账户并重新读取。",
        "uncertain" => "保存结果待核对。请重新读取并检查清单，勿重复提交。",
        "conflict" => "列表或提醒事项已有变化。请重新读取，检查名称和最新内容后再编辑。",
        "readonly" or "complex" => "这条提醒事项或所选属性只能查看。请在 Apple 设备上编辑。",
        "target" => "清单或连接已变化。请重新选择同一账户内的个人清单。",
        "repeat" => "重复规则或结束条件不受当前清单支持，请检查后重试。",
        "lastList" => "请保留账户的默认列表和至少一个个人列表。",
        "sections" => "未能确认完整的分区归属。请重新读取清单，保留原有分区。",
        "children" => "请先处理子任务，再删除这条提醒事项。",
        "person" => "此账户还没有可确认的紧急闹钟信息。请先在 iPhone 上设置一次紧急提醒并刷新。",
        "date" => "请检查日期和时间。紧急提醒需指定时间，夏令时跳过或重复的时间暂不支持。",
        "tags" => "用空格分隔标签。每个标签限 64 个字母、数字、汉字、下划线或连字符，最多 32 个。",
        "url" => "请输入完整的 http 或 https 网址，请勿包含账户信息。",
        "image" => "请选择可读取的 JPEG 或 PNG 图片，转换后需小于 8 MB。",
        "location" => "请填写位置名称、经纬度及 50 到 10000 米之间的半径。",
        "limit" => "数据量超过单次处理上限。已保留原数据。",
        "input" => "请核对标题、备注和所选设置。",
        _ => "未能确认完整的 iCloud 数据。请重新读取。"
    };

    internal static string Priority(int value) => value switch
    {
        1 => "高", 5 => "中", 9 => "低", 0 => "无", _ => "自定"
    };
}
