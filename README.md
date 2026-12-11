# Agent Widget Windows

上游提交：4a083d4c46df35b4e464689655784e732c3573ad
启动：双击 AgentWidget.exe。当前构建把配置、日志和额度缓存保存到程序目录下的 data 子目录。
编译：使用 Windows .NET Framework 4 的 csc.exe，以 winexe 为目标，引用 System.Management.dll、System.Windows.Forms.dll 和 System.Drawing.dll。


后台启动：AgentWidget.exe --background。点击通知区域图标切换显示，或双击桌面快捷方式唤回。关闭窗口时继续后台刷新，右键通知区域图标后选择退出小组件可结束进程。

底栏模式：默认跟随主显示器的 Windows 任务栏，从左缘起显示透明圆环、额度周期与百分比。开机登录时显示，仍可用托盘图标隐藏到后台；任务栏隐藏、空位不足或应用全屏覆盖时会让出位置。
Windows 任务栏：应用在后台运行，只在左下角显示透明额度，不占用应用按钮。右下角托盘提供显示、隐藏和退出操作。
