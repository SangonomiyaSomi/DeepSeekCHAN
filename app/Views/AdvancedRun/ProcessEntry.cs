namespace DeepSeekCHAN.Views.AdvancedRun;

/// <summary>进程选择器中展示的一行；只保留 AdvancedRun 需要的 PID、名称和路径。</summary>
public sealed record ProcessEntry(int Id, string Name, string ExecutablePath);
