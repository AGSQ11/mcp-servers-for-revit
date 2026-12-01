using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPSDK.API.Base;

namespace RevitMCPCommandSet.Commands.ExecuteDynamicCode
{
    /// <summary>
    /// 处理代码执行的命令类
    /// </summary>
    public class ExecuteCodeCommand : ExternalEventCommandBase
    {
        private const int DefaultTimeoutSeconds = 60;
        private const int MinTimeoutSeconds = 1;
        private const int MaxTimeoutSeconds = 1800;

        private ExecuteCodeEventHandler _handler => (ExecuteCodeEventHandler)Handler;

        public override string CommandName => "send_code_to_revit";

        public ExecuteCodeCommand(UIApplication uiApp)
            : base(new ExecuteCodeEventHandler(), uiApp)
        {
        }

        public override object Execute(JObject parameters, string requestId)
        {
            try
            {
                // 参数验证
                if (!parameters.ContainsKey("code"))
                {
                    throw new ArgumentException("Missing required parameter: 'code'");
                }

                // 解析代码和参数
                string code = parameters["code"].Value<string>();
                JArray parametersArray = parameters["parameters"] as JArray;
                object[] executionParameters = parametersArray?.ToObject<object[]>() ?? Array.Empty<object>();
                string transactionMode = parameters["transactionMode"]?.Value<string>() ?? ExecuteCodeEventHandler.TransactionModeAuto;

                // 超时(秒): 默认 60，范围 1-1800
                // Timeout in seconds: default 60, allowed range 1-1800.
                int timeoutSeconds = DefaultTimeoutSeconds;
                JToken timeoutToken = parameters["timeoutSeconds"];
                if (timeoutToken != null && timeoutToken.Type != JTokenType.Null)
                {
                    if (timeoutToken.Type != JTokenType.Integer
                        || timeoutToken.Value<long>() < MinTimeoutSeconds
                        || timeoutToken.Value<long>() > MaxTimeoutSeconds)
                    {
                        throw new ArgumentException(
                            $"'timeoutSeconds' must be an integer between {MinTimeoutSeconds} and {MaxTimeoutSeconds}");
                    }
                    timeoutSeconds = timeoutToken.Value<int>();
                }

                // 设置执行参数
                // 每次调用有自己的状态对象；等待并读取的都是这个对象，而不是处理器上的共享状态
                // Each call has its own state object; this object is what is waited on and read,
                // not shared state on the handler.
                ExecutionCall call = _handler.SetExecutionParameters(code, executionParameters, transactionMode);

                // 触发外部事件并等待本次调用完成
                ExternalEventRequest request;
                try
                {
                    request = Event.Raise();
                }
                catch (Exception)
                {
                    call.TryCancel();
                    throw;
                }
                if (request != ExternalEventRequest.Accepted && request != ExternalEventRequest.Pending)
                {
                    // Revit 拒绝了请求: 取消并立即失败，不等待超时
                    // Revit refused the request: cancel and fail at once instead of waiting for the timeout.
                    call.TryCancel();
                    throw new InvalidOperationException(
                        $"Revit refused the request to run the snippet (ExternalEventRequest.{request}). The snippet was cancelled and will not run.");
                }

                if (call.Wait(timeoutSeconds * 1000)) // 超时由 timeoutSeconds 决定(默认 1 分钟)
                {
                    return call.Result;
                }

                // 超时: 若调用尚未开始则取消它，使其今后不会在调用方已被告知失败后才运行
                // Timed out: cancel the call if it has not started, so it cannot run later after the caller was told it failed.
                if (call.TryCancel())
                {
                    throw new TimeoutException(
                        $"代码执行超时 ({timeoutSeconds}s) / Timed out after {timeoutSeconds}s before Revit started the snippet. It was cancelled and will not run. Revit may be busy or showing a dialog.");
                }
                if (call.Wait(0))
                {
                    return call.Result; // 刚好在超时的瞬间完成 / finished at the very moment of the timeout
                }
                throw new TimeoutException(
                    $"代码执行超时 ({timeoutSeconds}s) / Timed out after {timeoutSeconds}s: the snippet is still running in Revit and may still complete and change the model.");
            }
            catch (Exception ex)
            {
                throw new Exception($"执行代码失败: {ex.Message}", ex);
            }
        }
    }
}
