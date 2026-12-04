using SherpaOnnx;

namespace AgentBrook.Plugin.Tts;

/// <summary>
/// Kokoro (sherpa-onnx OfflineTts) 合成引擎封装——合成/播放分离（doc/Voice/07 §2.2）。
/// 纪律同 SenseVoiceEngine：懒加载（首次合成才建 ONNX session）、SemaphoreSlim(1,1) 串行
/// （ONNX session 非并发安全兜底）、停用/卸载经 Dispose 释放（doc/19 红线 2：零残留）。
///
/// 生命周期不变量（doc/Voice/08 v9 §4.5，评审三#4/七#1-2）：
/// ① 租约（lease）期间强引用保留引擎与 native 资源——Dispose/drain 超时**不得释放在途资源**；
/// ② pendingRelease 交接全程持 `_lifecycle` 锁（杜绝漏释放与重复释放）；
/// ③ 在途（_active>0）时禁止 remove-model（TtsPlugin 经 IsBusy 判定）；
/// ④ OS 文件锁不作为卸载安全保证——真正的保证是租约与强引用。
///
/// 关键配置（S0 实证）：v1.1 英文 G2P 走 misaki（sherpa-onnx v2.0 起已移除 espeak-ng 依赖，
/// DataDir 留空；GPL 灰区的 espeak-ng-data 不随模型分发）；中英 lexicon 三文件逗号分隔；
/// RuleFsts 挂 phone/date/number 归一化（数字、日期读法正确）。
/// </summary>
public sealed class KokoroTtsEngine : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);      // 合成串行（在途=持此信号量）
    private readonly object _lifecycle = new();            // 租约计数与释放交接的唯一锁
    private readonly Action<string> _log;
    private OfflineTts? _tts;
    private string _modelDir = "";
    private bool _disposed;
    private bool _pendingRelease;                          // drain 超时后由最后租约延迟释放
    private bool _pendingReset;                            // Reset 排空超时：最后租约退出时释放 _tts（对象保持可复用）
    private int _active;                                   // 在途合成租约数

    public KokoroTtsEngine(Action<string> log) => _log = log;

    /// <summary>引擎是否已加载内存（遥测/日志用）。</summary>
    public bool IsLoaded => _tts is not null;

    /// <summary>当前输出采样率（未加载为 0）。</summary>
    public int SampleRate => _tts?.SampleRate ?? 0;

    /// <summary>是否有在途合成（remove-model 门卫用）。</summary>
    public bool IsBusy { get { lock (_lifecycle) return _active > 0; } }

    /// <summary>绑定模型目录（不加载；首次合成时懒加载）。目录内缺关键文件返回 false。</summary>
    public bool Bind(string modelDir)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(Path.Combine(modelDir, "model.int8.onnx"))) return false;
        if (_modelDir == modelDir && _tts is not null) return true;
        if (_modelDir != modelDir)
        {
            Reset();
        }
        _modelDir = modelDir;
        return true;
    }

    /// <summary>
    /// 释放已加载引擎（换模型组/重装模型时调用；对象保持可复用——下次合成按当前 _modelDir
    /// 重新懒加载）。有界排空：在途合成超时未完成时转延迟释放（最后租约退出时释放），本方法立即返回。
    /// 注意：不得置 _disposed（那是 Dispose/TryDrain 的永久销毁语义，拒一切新租约）——
    /// 曾致 install-model 后 Bind/Generate 全抛 ObjectDisposedException（真机 2026-11-16）。
    /// </summary>
    public void Reset()
    {
        if (_gate.Wait(TimeSpan.FromSeconds(10)))
        {
            try
            {
                lock (_lifecycle) { _pendingReset = false; }
                ReleaseIfPending();
                return;
            }
            finally
            {
                _gate.Release();
            }
        }
        lock (_lifecycle)
        {
            if (_active == 0)
            {
                ReleaseIfPending();
            }
            else
            {
                _pendingReset = true;
                _log("[tts] Reset 排空超时——在途合成完成后延迟释放（对象保持可复用）");
            }
        }
    }

    /// <summary>
    /// 同步合成（调用方负责 Task.Run + 超时；超时放弃等待时租约仍在、由 drain/延迟释放语义兜住）。
    /// sid=音色在 voices.bin 中的序号。返回 (采样率, float[-1..1] 样本)；失败抛异常由调用方归类错误码。
    /// </summary>
    public (int SampleRate, float[] Samples) Generate(string text, float speed, int sid, CancellationToken ct)
    {
        BeginLease();
        try
        {
            ct.ThrowIfCancellationRequested();
            _gate.Wait(ct);
            try
            {
                if (_tts is null)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    _tts = new OfflineTts(BuildConfig(_modelDir));
                    _log($"[tts] 引擎懒加载完成（{sw.ElapsedMilliseconds}ms, {_tts.SampleRate}Hz）");
                }
                var audio = _tts.Generate(text, speed, sid);
                return (audio.SampleRate, audio.Samples);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            EndLease();
        }
    }

    private void BeginLease()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _active++;
        }
    }

    private void EndLease()
    {
        OfflineTts? toRelease = null;
        lock (_lifecycle)
        {
            _active--;
            if (_active == 0 && _tts is not null)
            {
                if (_disposed && _pendingRelease)
                {
                    toRelease = _tts;
                    _tts = null;
                }
                else if (_pendingReset)
                {
                    toRelease = _tts;
                    _tts = null;
                    _pendingReset = false;
                }
            }
        }
        toRelease?.Dispose();
    }

    private void ReleaseIfPending()
    {
        OfflineTts? toRelease = null;
        lock (_lifecycle)
        {
            if (_tts is not null)
            {
                toRelease = _tts;
                _tts = null;
            }
        }
        toRelease?.Dispose();
    }

    private OfflineTtsConfig BuildConfig(string dir)
    {
        var kokoro = new OfflineTtsKokoroModelConfig
        {
            Model = Path.Combine(dir, "model.int8.onnx"),
            Voices = Path.Combine(dir, "voices.bin"),
            Tokens = Path.Combine(dir, "tokens.txt"),
            Lexicon = string.Join(",",
                Path.Combine(dir, "lexicon-zh.txt"),
                Path.Combine(dir, "lexicon-us-en.txt"),
                Path.Combine(dir, "lexicon-gb-en.txt")),
            DictDir = Path.Combine(dir, "dict"),
            DataDir = "",   // sherpa-onnx v2.0 起 espeak-ng 已移除；espeak-ng-data 不随模型分发（R2 定案）
        };
        var cfg = new OfflineTtsConfig
        {
            RuleFsts = string.Join(",",
                Path.Combine(dir, "phone-zh.fst"),
                Path.Combine(dir, "date-zh.fst"),
                Path.Combine(dir, "number-zh.fst")),
            MaxNumSentences = 1,
        };
        cfg.Model.Kokoro = kokoro;
        cfg.Model.NumThreads = 2;
        cfg.Model.Debug = 0;
        return cfg;
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            _disposed = true;
        }
        // 有界排空：正常（秒级）等待在途合成；超时转 pendingRelease 延迟释放
        if (_gate.Wait(TimeSpan.FromSeconds(30)))
        {
            try
            {
                ReleaseIfPending();
                return;
            }
            finally
            {
                _gate.Release();
            }
        }
        lock (_lifecycle)
        {
            if (_active == 0)
            {
                ReleaseIfPending();
            }
            else
            {
                _pendingRelease = true;
                _log("[tts] Dispose 排空超时——在途合成完成后延迟释放");
            }
        }
        // 注意：本方法不 Dispose _gate（延迟释放路径 EndLease 仍需 _gate.Release）；
        // 信号量最终随进程回收（SemaphoreSlim 无句柄泄漏面）。
    }
}
