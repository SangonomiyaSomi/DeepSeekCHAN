using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DeepSeekCHAN.Services.AdvancedRun;

/// <summary>把上次使用的选项保存到本程序自己的设置目录；密码通过 [JsonIgnore] 排除。</summary>
public static class AdvancedRunStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeepSeekCHAN", "advancedrun.json");

    public static AdvancedRunOptions Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AdvancedRunOptions();
            var options = JsonSerializer.Deserialize<AdvancedRunOptions>(File.ReadAllText(FilePath), JsonOptions);
            if (options is null) return new AdvancedRunOptions();
            options.EnvironmentVariables ??= new List<string>();
            return options;
        }
        catch
        {
            return new AdvancedRunOptions();
        }
    }

    public static void Save(AdvancedRunOptions options)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(options, JsonOptions),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // 设置保存失败不应影响运行主流程。
        }
    }
}
