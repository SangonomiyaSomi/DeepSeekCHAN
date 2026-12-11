using Microsoft.UI.Dispatching;

namespace DeepSeekCHAN.Services;

/// <summary>UI 线程的 DispatcherQueue 单例，供后台线程安全地回送属性变更/日志。</summary>
public static class UiThread
{
    public static DispatcherQueue? Queue { get; set; }

    public static bool HasAccess => Queue is null || Queue.HasThreadAccess;

    public static void Post(System.Action action)
    {
        var queue = Queue;
        if (queue is null || queue.HasThreadAccess)
        {
            action();
            return;
        }

        queue.TryEnqueue(() => action());
    }
}
