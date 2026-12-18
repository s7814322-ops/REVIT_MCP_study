using System;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCP.Core;
using RevitMCP.Models;

namespace RevitMCP.Agent
{
    // The in-process panel shares Revit's UI thread, not the external client's socket.
    // Construct during OnStartup. Only one approved call may be pending at a time.
    internal sealed class AbbyAgentEvent : IExternalEventHandler, IDisposable
    {
        private readonly ExternalEvent _event;
        private Action<UIApplication> _pending;
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        internal AbbyAgentEvent() { _event = ExternalEvent.Create(this); }
        public string GetName() => "Abby built-in assistant";
        public void Execute(UIApplication ui) => Interlocked.Exchange(ref _pending, null)?.Invoke(ui);

        internal async Task<McpToolCallResult> InvokeAsync(string name, JObject args, CancellationToken token)
        {
            var result = new TaskCompletionSource<McpToolCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token))
            {
                cancel.CancelAfter(TimeSpan.FromSeconds(60));
                Action<UIApplication> call = ui =>
                {
                    if (cancel.IsCancellationRequested) { result.TrySetCanceled(); return; }
                    try
                    {
                        var response = new CommandExecutor(ui).ExecuteCommand(new RevitCommandRequest
                        {
                            CommandName = name == "query_elements_with_filter" ? "query_elements" : name,
                            Parameters = args ?? new JObject(),
                            RequestId = Guid.NewGuid().ToString("N")
                        });
                        if (!response.Success)
                        {
                            result.TrySetResult(new McpToolCallResult { IsError = true, Content = response.Error });
                            return;
                        }
                        var data = response.Data == null ? JValue.CreateNull() : JToken.FromObject(response.Data);
                        if (data is JObject obj && obj["ImageBase64"]?.Type == JTokenType.String)
                        {
                            obj["ImageSummary"] = "base64 length: " + obj["ImageBase64"].ToString().Length;
                            obj.Remove("ImageBase64");
                        }
                        result.TrySetResult(new McpToolCallResult { Content = data.ToString(Formatting.Indented) });
                    }
                    catch (Exception ex) { result.TrySetException(ex); }
                };
                if (Interlocked.CompareExchange(ref _pending, call, null) != null)
                    throw new InvalidOperationException("AI 助手仍有等待中的工具。");
                // Cancellation can withdraw a queued request, never replay a started transaction.
                using (cancel.Token.Register(() =>
                {
                    if (Interlocked.CompareExchange(ref _pending, null, call) == call) result.TrySetCanceled();
                }))
                {
                    try
                    {
                        cancel.Token.ThrowIfCancellationRequested();
                        var status = _event.Raise();
                        if (status != ExternalEventRequest.Accepted && status != ExternalEventRequest.Pending)
                            throw new InvalidOperationException("Revit 無法排入工具：" + status);
                        return await result.Task.ConfigureAwait(false);
                    }
                    finally { Interlocked.CompareExchange(ref _pending, null, call); }
                }
            }
        }
        public void Dispose() { _shutdown.Cancel(); _event.Dispose(); }
    }
}
