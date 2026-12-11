using Microsoft.UI.Xaml;

namespace DeepSeekCHAN.Services;

public static class PickerHelper
{
    public static Task<string?> PickFileAsync(Window window, string filter = "*")
        => Task.FromResult(NativeFileDialog.PickFile(window, filter));

    public static Task<string?> PickFolderAsync(Window window)
        => Task.FromResult(NativeFileDialog.PickFolder(window));

    public static Task<string?> PickSaveFileAsync(Window window, string suggestedName, string extension, string typeLabel)
        => Task.FromResult(NativeFileDialog.PickSaveFile(window, suggestedName, extension, typeLabel));
}
