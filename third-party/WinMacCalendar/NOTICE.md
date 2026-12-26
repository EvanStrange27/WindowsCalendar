# WinMacCalendar

原文件为 [Yummy-He/WinMacCalendar · Services/Desktop.cs](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/Services/Desktop.cs)，固定提交 `bc25401fa23aa8a744419f796ea5c7514e76cdfd`。本目录的 LICENSE 为原项目 MPL-2.0 许可。

WindowsCalendar 中的 [src/Desktop/DesktopLayer.cs](../../src/Desktop/DesktopLayer.cs) 及其修改沿用 MPL-2.0。保留桌面宿主检测、工具窗与层级保护，移除启动项、内存整理、对话框样式、辅助窗和全局钩子，改为按图标宿主校正层级。为本应用的分层窗口增加可恢复的点击穿透开关。

同一提交的 [Widget/CalendarCard.cs、AgendaViews.cs、TimelineViews.cs](https://github.com/Yummy-He/WinMacCalendar/tree/bc25401fa23aa8a744419f796ea5c7514e76cdfd/Widget) 和 [Services/Dates.cs](https://github.com/Yummy-He/WinMacCalendar/blob/bc25401fa23aa8a744419f796ea5c7514e76cdfd/Services/Dates.cs) 移至 `src/Desktop/Widgets/`，同样沿用 MPL-2.0。调整命名空间、提示时间、未连接提示、轮廓可见性、字体与日期数字绘制，采用本项目的视图数据。未分发上游字体或图标。

时间线保留当天按跨度拆栏的布局。调整当前时刻指示线避开小时刻度，使用本项目的卡片背景不透明度范围。对应版本的完整源码见 [WindowsCalendar 发行页](https://github.com/EvanStrange27/WindowsCalendar/releases) 中的 WindowsCalendar-Source.zip。可从程序集信息版本核对源码提交。
