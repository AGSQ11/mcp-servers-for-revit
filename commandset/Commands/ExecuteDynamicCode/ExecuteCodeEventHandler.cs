using System.IO;
using System.Reflection;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Newtonsoft.Json;
using RevitMCPSDK.API.Interfaces;

namespace RevitMCPCommandSet.Commands.ExecuteDynamicCode
{
    /// <summary>
    /// 处理代码执行的外部事件处理器
    /// </summary>
    public class ExecuteCodeEventHandler : IExternalEventHandler, IWaitableExternalEventHandler
    {
        public const string TransactionModeAuto = "auto";
        public const string TransactionModeNone = "none";

        // 序列化结果的最大字符数，超出部分会被截断并明确标记
        // Maximum number of characters of the serialized result; anything beyond is cut and flagged.
        public const int MaxResultChars = 1000000;
        // 序列化结果时允许的最大嵌套深度
        // Maximum nesting depth when serializing the result.
        private const int MaxResultDepth = 32;
        // 序列化时允许吞掉的错误(抛异常的属性、过深的值)上限；超过则停止序列化。
        // 每个被吞掉的错误都是一次异常，成本很高，不加限制时无限图会运行很久。
        // Maximum number of swallowed errors (throwing properties, over-deep values) while serializing; past it
        // serialization stops. Each swallowed error is a thrown exception and costs real time, so without a
        // limit an unbounded graph keeps the UI thread busy for a very long time.
        private const int MaxSerializationErrors = 1000;

        // 当前(最新)的一次调用。每次调用有自己的状态对象，避免超时的旧调用把结果写入新调用
        // The current (most recent) call. Every call has its own state object, so a timed-out older call
        // can never deliver its result to a newer call.
        private volatile ExecutionCall _current;

        // 最新一次调用的执行结果信息
        public ExecutionResultInfo ResultInfo => _current?.Result;

        // 状态同步对象
        public bool TaskCompleted => _current != null && _current.Wait(0);

        // 设置要执行的代码和参数；返回本次调用的状态对象，调用方应从该对象读取结果
        // Set the code and parameters to run; returns this call's state object, from which the caller reads the result.
        public ExecutionCall SetExecutionParameters(string code, object[] parameters = null, string transactionMode = TransactionModeAuto)
        {
            var call = new ExecutionCall(
                code,
                parameters ?? Array.Empty<object>(),
                transactionMode == TransactionModeNone ? TransactionModeNone : TransactionModeAuto);
            _current = call;
            return call;
        }

        // 等待执行完成 - IWaitableExternalEventHandler接口实现(等待最新一次调用)
        public bool WaitForCompletion(int timeoutMilliseconds = 10000)
        {
            // 每次调用都有全新的等待句柄，无需 Reset，也就不会丢失信号。
            // Every call has a fresh wait handle, so nothing is reset and no signal can be lost.
            var call = _current;
            return call != null && call.Wait(timeoutMilliseconds);
        }

        public void Execute(UIApplication app)
        {
            // 只处理调用开始时的最新调用，且每个调用只执行一次
            // Take a snapshot of the current call at the start, and run each call at most once.
            var call = _current;
            if (call == null || Interlocked.Exchange(ref call.Started, 1) == 1)
            {
                return;
            }

            var info = new ExecutionResultInfo();
            call.Result = info;

            try
            {
                var uiDoc = app.ActiveUIDocument;
                if (uiDoc == null && call.TransactionMode != TransactionModeNone)
                {
                    throw new InvalidOperationException(
                        "No document is open in Revit, so the snippet cannot run inside a transaction. " +
                        "Open a project, or call again with transactionMode \"none\" (document and uiDocument are then null; uiApplication is still available).");
                }
                var doc = uiDoc?.Document;

                object result;
                if (call.TransactionMode == TransactionModeNone)
                {
                    result = CompileAndExecuteCode(
                        code: call.Code,
                        doc: doc,
                        uiDoc: uiDoc,
                        uiApp: app,
                        parameters: call.Parameters
                    );
                }
                else
                {
                    using (var transaction = new Transaction(doc, "执行AI代码"))
                    {
                        transaction.Start();

                        result = CompileAndExecuteCode(
                            code: call.Code,
                            doc: doc,
                            uiDoc: uiDoc,
                            uiApp: app,
                            parameters: call.Parameters
                        );

                        // 提交未成功(例如被 Revit 回滚)必须报告为失败
                        // A commit that did not succeed (for example rolled back by Revit) must be reported as a failure.
                        var status = transaction.Commit();
                        if (status != TransactionStatus.Committed)
                        {
                            throw new InvalidOperationException(
                                $"Revit did not commit the transaction (status: {status}). The snippet's changes were not applied.");
                        }
                    }
                }

                SerializeResult(result, info);
                info.Success = true;
            }
            catch (Exception ex)
            {
                info.Success = false;
                info.ErrorMessage = $"执行失败: {DescribeException(ex)}";
            }
            finally
            {
                call.Complete();
            }
        }

        // 序列化结果: 忽略循环引用、限制嵌套深度、单个属性出错不影响整体；
        // 输出超过上限时立即停止序列化(而不是先序列化完再截断)，并明确标记截断
        // Serialize the result: ignore reference loops, limit depth, survive throwing properties.
        // Serialization STOPS as soon as the output passes the cap (it is not serialized fully and cut
        // afterwards), and the truncation is flagged explicitly.
        private static void SerializeResult(object result, ExecutionResultInfo info)
        {
            int errorCount = 0;
            bool depthExceeded = false;
            bool overBudget = false;
            bool tooManyErrors = false;
            int swallowed = 0;
            var errorSamples = new List<string>();
            var budget = new BudgetTextWriter(MaxResultChars);

            var settings = new JsonSerializerSettings
            {
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                Error = (sender, args) =>
                {
                    // 预算异常不能被吞掉(Handled 保持 false)，否则序列化不会停止。
                    // 以预算状态为准，而不只看异常类型: 异常可能被包装成别的类型，而写入器在耗尽后会丢弃所有输出。
                    // The budget exception must not be swallowed (Handled stays false), or serialization would not stop.
                    // The budget STATE decides, not only the exception type: the exception may arrive wrapped in another
                    // type, and the writer discards all output once exhausted.
                    if (tooManyErrors || budget.Exhausted || args.ErrorContext.Error is ResultBudgetExceededException)
                    {
                        return;
                    }
                    if (++swallowed > MaxSerializationErrors)
                    {
                        // 同样不吞掉，让序列化停止
                        // Not swallowed either, so serialization stops.
                        tooManyErrors = true;
                        return;
                    }
                    args.ErrorContext.Handled = true;
                    if (args.ErrorContext.Error is ResultDepthExceededException)
                    {
                        depthExceeded = true;
                        return;
                    }
                    errorCount++;
                    if (errorSamples.Count < 5)
                    {
                        var error = args.ErrorContext.Error;
                        errorSamples.Add($"{args.ErrorContext.Path}: {(error.InnerException ?? error).Message}");
                    }
                }
            };

            try
            {
                using (var writer = new DepthLimitedJsonWriter(budget, MaxResultDepth))
                {
                    writer.AutoCompleteOnClose = false;
                    writer.CloseOutput = false;
                    JsonSerializer.Create(settings).Serialize(writer, result);
                }
            }
            catch (Exception) when (budget.Exhausted || tooManyErrors)
            {
                overBudget = budget.Exhausted;
            }
            string json = budget.ToString();

            var notes = new List<string>();
            if (overBudget)
            {
                // 约定: 因预算停止时真实长度未知，originalLength 为 -1
                // Convention: when serialization stopped at the budget the true length is unknown and originalLength is -1.
                if (json.Length > 0 && char.IsHighSurrogate(json[json.Length - 1]))
                    json = json.Substring(0, json.Length - 1);
                info.Truncated = true;
                info.OriginalLength = -1;
                notes.Add($"Serialization stopped at the {MaxResultChars}-character limit; the output is incomplete and its full length is unknown (originalLength is -1).");
            }
            else
            {
                info.OriginalLength = json.Length;
            }
            if (tooManyErrors)
            {
                // 同样无法得知真实长度
                // The true length is unknown here as well.
                info.Truncated = true;
                info.OriginalLength = -1;
                notes.Add($"Serialization stopped after more than {MaxSerializationErrors} unreadable members or over-deep values; the output is incomplete and its full length is unknown (originalLength is -1). Return plain data instead of Revit API objects.");
            }
            if (depthExceeded)
            {
                info.Truncated = true;
                notes.Add($"Values nested deeper than {MaxResultDepth} levels were omitted or replaced by null.");
            }
            if (errorCount > 0)
            {
                notes.Add($"{errorCount} member(s) could not be serialized and were omitted or nulled: {string.Join("; ", errorSamples)}");
            }

            info.Result = json;
            info.SerializationNotes = string.Join(" ", notes);
        }

        // 还原真实异常(去掉 TargetInvocationException / 单个内部异常的 AggregateException)，
        // 返回类型、消息、堆栈和内部异常消息
        // Unwrap to the real exception (TargetInvocationException, AggregateException with a single inner)
        // and describe its type, message, stack trace and inner exception messages.
        private static string DescribeException(Exception ex)
        {
            while (true)
            {
                if (ex is TargetInvocationException && ex.InnerException != null)
                    ex = ex.InnerException;
                else if (ex is AggregateException agg && agg.InnerExceptions.Count == 1)
                    ex = agg.InnerExceptions[0];
                else
                    break;
            }

            if (ex is CodeCompilationException)
                return ex.Message;

            var sb = new StringBuilder();
            sb.Append(ex.GetType().FullName).Append(": ").Append(ex.Message);
            if (!string.IsNullOrEmpty(ex.StackTrace))
                sb.Append("\nStack trace:\n").Append(ex.StackTrace);
            AppendInnerExceptions(sb, ex, 0);
            return sb.ToString();
        }

        private static void AppendInnerExceptions(StringBuilder sb, Exception ex, int depth)
        {
            if (depth > 10) return;

            IEnumerable<Exception> inners = ex is AggregateException agg
                ? (IEnumerable<Exception>)agg.InnerExceptions
                : (ex.InnerException != null ? new[] { ex.InnerException } : Array.Empty<Exception>());

            foreach (var inner in inners)
            {
                sb.Append("\nInner exception: ").Append(inner.GetType().FullName).Append(": ").Append(inner.Message);
                AppendInnerExceptions(sb, inner, depth + 1);
            }
        }

        private object CompileAndExecuteCode(string code, Document doc, UIDocument uiDoc, UIApplication uiApp, object[] parameters)
        {
            // 包装代码以规范入口点；#line 1 使报告的行号与发送的代码一致
            // Wrap the code to fix the entry point; #line 1 makes reported line numbers match the code sent.
            var codePrefix = $@"
using System;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System.Collections.Generic;

namespace AIGeneratedCode
{{
    public static class CodeExecutor
    {{
        public static object Execute(Document document, UIDocument uiDocument, UIApplication uiApplication, object[] parameters)
        {{
            // 用户代码入口
#line 1
";
            var codeSuffix = $@"
        }}
    }}
}}";
            var wrappedCode = codePrefix + code + codeSuffix;

            var syntaxTree = CSharpSyntaxTree.ParseText(wrappedCode);

            // 添加必要的程序集引用（引用所有已加载的程序集）
            var references = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location))
                .Cast<MetadataReference>()
                .ToList();

            // 编译代码
            var compilation = CSharpCompilation.Create(
                "AIGeneratedCode",
                syntaxTrees: new[] { syntaxTree },
                references: references,
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            );

            using (var ms = new MemoryStream())
            {
                var result = compilation.Emit(ms);

                // 处理编译结果
                if (!result.Success)
                {
                    var errors = string.Join("\n", result.Diagnostics
                        .Where(d => d.Severity == DiagnosticSeverity.Error)
                        .Select(d =>
                        {
                            int start = d.Location.SourceSpan.Start;
                            bool inUserCode = d.Location.IsInSource
                                && start >= codePrefix.Length
                                && start <= codePrefix.Length + code.Length;
                            if (inUserCode)
                            {
                                // 1 基行号，由 #line 1 映射到用户代码
                                // 1-based line, mapped to the user code by #line 1.
                                var pos = d.Location.GetMappedLineSpan().StartLinePosition;
                                return $"{d.Id} at line {pos.Line + 1}, column {pos.Character + 1}: {d.GetMessage()}";
                            }
                            return $"{d.Id} (not in the submitted code; check that every path returns a value and braces are balanced): {d.GetMessage()}";
                        }));
                    throw new CodeCompilationException($"代码编译错误 / Compilation failed:\n{errors}");
                }

                // 反射调用执行方法
                ms.Seek(0, SeekOrigin.Begin);
                var assembly = Assembly.Load(ms.ToArray());
                var executorType = assembly.GetType("AIGeneratedCode.CodeExecutor");
                var executeMethod = executorType.GetMethod("Execute");

                return executeMethod.Invoke(null, new object[] { doc, uiDoc, uiApp, parameters });
            }
        }

        public string GetName()
        {
            return "执行AI代码";
        }
    }

    // 执行结果数据结构
    public class ExecutionResultInfo
    {
        [JsonProperty("success")]
        public bool Success { get; set; }

        [JsonProperty("result")]
        public string Result { get; set; }

        [JsonProperty("errorMessage")]
        public string ErrorMessage { get; set; } = string.Empty;

        // 结果被截断(超长或嵌套过深)时为 true
        // True when the result was cut (too long or nested too deeply).
        [JsonProperty("truncated")]
        public bool Truncated { get; set; }

        // 序列化结果的字符数；因长度上限而停止时真实长度未知，此时为 -1
        // Length in characters of the serialized result; -1 when serialization stopped at the length limit and the true length is unknown.
        [JsonProperty("originalLength")]
        public int OriginalLength { get; set; }

        // 序列化过程中的说明(截断、被省略的成员)
        // Notes about serialization (cuts, omitted members).
        [JsonProperty("serializationNotes")]
        public string SerializationNotes { get; set; } = string.Empty;
    }

    // 单次调用的状态: 代码、参数、事务模式、自己的等待句柄和自己的结果
    // State of one call: code, parameters, transaction mode, its own wait handle and its own result.
    public class ExecutionCall
    {
        internal ExecutionCall(string code, object[] parameters, string transactionMode)
        {
            Code = code;
            Parameters = parameters;
            TransactionMode = transactionMode;
        }

        internal string Code { get; }
        internal object[] Parameters { get; }
        internal string TransactionMode { get; }

        // 0 = 尚未开始, 1 = 已开始 (用于保证只执行一次)
        // 0 = not started, 1 = started (guarantees a call runs at most once).
        internal int Started;

        private readonly ManualResetEvent _done = new ManualResetEvent(false);

        public ExecutionResultInfo Result { get; internal set; }

        public bool Wait(int timeoutMilliseconds) => _done.WaitOne(timeoutMilliseconds);

        internal void Complete() => _done.Set();

        // 尝试在调用开始前取消: 抢占与 Execute 相同的标志。返回 true 表示该调用从未开始，今后也不会运行
        // Try to cancel before the call starts by claiming the same flag Execute uses. True means the call
        // never started and now never will.
        internal bool TryCancel() => Interlocked.CompareExchange(ref Started, 1, 0) == 0;
    }

    // 输出超过上限时抛出，不会被序列化器的错误处理器吞掉，从而真正停止序列化
    // Thrown when the output passes the cap; never swallowed by the serializer's error handler, so serialization really stops.
    internal class ResultBudgetExceededException : Exception
    {
        public ResultBudgetExceededException() : base("Result length limit reached") { }
    }

    // 最多接收 limit 个字符，超出时丢弃多余部分并抛出 ResultBudgetExceededException；之后的写入被忽略
    // Accepts at most `limit` characters; on overflow it keeps what fits, throws ResultBudgetExceededException, and ignores later writes.
    internal class BudgetTextWriter : TextWriter
    {
        private readonly StringBuilder _sb = new StringBuilder();
        private readonly int _limit;

        public BudgetTextWriter(int limit) { _limit = limit; }

        public bool Exhausted { get; private set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (Exhausted) return;
            if (_sb.Length >= _limit) { Exhausted = true; throw new ResultBudgetExceededException(); }
            _sb.Append(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            if (Exhausted) return;
            int room = _limit - _sb.Length;
            if (count <= room) { _sb.Append(buffer, index, count); return; }
            _sb.Append(buffer, index, room);
            Exhausted = true;
            throw new ResultBudgetExceededException();
        }

        public override void Write(string value)
        {
            if (Exhausted || value == null) return;
            int room = _limit - _sb.Length;
            if (value.Length <= room) { _sb.Append(value); return; }
            _sb.Append(value, 0, room);
            Exhausted = true;
            throw new ResultBudgetExceededException();
        }

        public override string ToString() => _sb.ToString();
    }

    // 编译错误(消息已包含全部诊断信息，不需要堆栈)
    // Compilation errors (the message already holds all diagnostics; no stack trace needed).
    internal class CodeCompilationException : Exception
    {
        public CodeCompilationException(string message) : base(message) { }
    }

    // 序列化嵌套超过上限时抛出，由序列化器的错误处理器吞掉(该值被省略或以 null 代替)
    // Thrown when serialization nests too deep; swallowed by the serializer's error handler (the value is omitted or written as null).
    internal class ResultDepthExceededException : Exception
    {
        public ResultDepthExceededException(int maxDepth)
            : base($"Maximum depth of {maxDepth} exceeded") { }
    }

    // Json.NET 在写入时不检查 MaxDepth，因此在写入器中自行限制深度
    // Json.NET does not enforce MaxDepth when writing, so the depth limit is enforced in the writer.
    internal class DepthLimitedJsonWriter : JsonTextWriter
    {
        private readonly int _maxDepth;

        public DepthLimitedJsonWriter(TextWriter textWriter, int maxDepth) : base(textWriter)
        {
            _maxDepth = maxDepth;
        }

        public override void WriteStartObject()
        {
            if (Top >= _maxDepth) throw new ResultDepthExceededException(_maxDepth);
            base.WriteStartObject();
        }

        public override void WriteStartArray()
        {
            if (Top >= _maxDepth) throw new ResultDepthExceededException(_maxDepth);
            base.WriteStartArray();
        }
    }
}
