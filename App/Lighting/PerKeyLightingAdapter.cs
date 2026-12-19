using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OmenSuperHub.App.Lighting
{
    internal sealed class PerKeyLightingAdapter : IAudioLightingSink, IDisposable
    {
        private readonly IPerKeyHardware hardware;
        private readonly SerialLightingQueue queue;
        private readonly bool ownsQueue;
        private bool disposed;

        public PerKeyLightingAdapter(IPerKeyHardware hardware, KeyboardLayout layout)
            : this(hardware, layout, new SerialLightingQueue(), true)
        {
        }

        internal PerKeyLightingAdapter(IPerKeyHardware hardware, KeyboardLayout layout, SerialLightingQueue queue)
            : this(hardware, layout, queue, false)
        {
        }

        private PerKeyLightingAdapter(IPerKeyHardware hardware, KeyboardLayout layout, SerialLightingQueue queue, bool ownsQueue)
        {
            this.hardware = hardware ?? throw new ArgumentNullException("hardware");
            this.queue = queue ?? throw new ArgumentNullException("queue");
            this.ownsQueue = ownsQueue;
            Layout = layout ?? throw new ArgumentNullException("layout");
            if (!layout.IsWritable)
                throw new InvalidOperationException("只有已验证的笔记本键盘布局才能创建写入适配器。");
        }

        public KeyboardLayout Layout { get; private set; }
        public bool IsOpen { get { return hardware.IsOpen; } }
        public PerKeyEndpoint ActiveEndpoint { get { return hardware.ActiveEndpoint; } }

        internal void ChangeLayout(KeyboardLayout layout)
        {
            if (layout == null || !layout.IsWritable)
                throw new InvalidOperationException("只有已验证的笔记本键盘布局才能用于写入。");
            Layout = layout;
        }

        public async Task<int> GetKeyboardLanguageAsync(CancellationToken cancellationToken)
        {
            int language = 0;
            LightingResult result = await queue.Enqueue(async token =>
            {
                language = await hardware.GetKeyboardLanguageAsync(token).ConfigureAwait(false);
                return LightingResult.Ok("键盘语言已读取。");
            }).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!result.Success)
                throw new InvalidOperationException(result.Message);
            return language;
        }

        public Task<LightingResult> ApplyStaticAsync(IDictionary<string, RgbColor> colors, int brightness, bool saveToFlash)
        {
            if (disposed)
                return Task.FromResult(LightingResult.Fail("逐键灯控适配器已释放。"));
            try
            {
                RgbChannels channels = PerKeyPacketBuilder.Build(Layout, colors, RgbColor.Black);
                return queue.Enqueue(async token =>
                {
                    bool success = await ExecuteWithRetry(
                        t => hardware.SetStaticAsync(channels, brightness, saveToFlash, t), token).ConfigureAwait(false);
                    return success ? LightingResult.Ok(saveToFlash ? "逐键颜色已应用并写入 Flash。" : "逐键颜色已应用，未写入 Flash。")
                        : LightingResult.Fail("MCU 拒绝了静态逐键颜色、亮度或 Flash 写入。");
                });
            }
            catch (Exception ex)
            {
                return Task.FromResult(LightingResult.Fail(ex.Message));
            }
        }

        public Task<LightingResult> ApplyAnimationAsync(LightingEffectProfile effect, int brightness)
        {
            if (disposed)
                return Task.FromResult(LightingResult.Fail("逐键灯控适配器已释放。"));
            try
            {
                LightingEffectValidator.Validate(effect);
                if (effect.Effect == 14)
                    return Task.FromResult(LightingResult.Fail("音频灯效必须由实时音频运行器驱动。"));
                return queue.Enqueue(async token =>
                {
                    bool success = await ExecuteWithRetry(
                        t => hardware.SetAnimationAsync(effect, brightness, effect.SaveToFlash, t), token).ConfigureAwait(false);
                    return success ? LightingResult.Ok(effect.SaveToFlash ? "动画已应用并写入 Flash。" : "动画已应用，未写入 Flash。")
                        : LightingResult.Fail("MCU 拒绝了动画、亮度或 Flash 写入。");
                }, true);
            }
            catch (Exception ex)
            {
                return Task.FromResult(LightingResult.Fail(ex.Message));
            }
        }

        public Task<LightingResult> ApplyAudioLevelAsync(int innerBrightness, int outerBrightness, IList<RgbColor> colors)
        {
            if (disposed)
                return Task.FromResult(LightingResult.Fail("逐键灯控适配器已释放。"));
            return queue.Enqueue(async token =>
            {
                token.ThrowIfCancellationRequested();
                bool success = await hardware.SetAudioLevelAsync(innerBrightness, outerBrightness, colors, token).ConfigureAwait(false);
                return success ? LightingResult.Ok("音频帧已应用。") : LightingResult.Fail("MCU 拒绝了音频灯效帧。");
            }, true);
        }

        public Task<LightingResult> SetBrightnessAsync(int brightness)
        {
            if (disposed)
                return Task.FromResult(LightingResult.Fail("逐键灯控适配器已释放。"));
            return queue.Enqueue(async token =>
            {
                bool success = await ExecuteWithRetry(t => hardware.SetBrightnessAsync(brightness, t), token).ConfigureAwait(false);
                return success ? LightingResult.Ok("亮度已应用。") : LightingResult.Fail("MCU 拒绝了亮度设置。");
            });
        }

        public Task<LightingResult> SetOffAsync()
        {
            if (disposed)
                return Task.FromResult(LightingResult.Fail("逐键灯控适配器已释放。"));
            return queue.Enqueue(async token =>
            {
                bool success = await ExecuteWithRetry(t => hardware.SetOffAsync(t), token).ConfigureAwait(false);
                return success ? LightingResult.Ok("键盘灯光已关闭。") : LightingResult.Fail("MCU 拒绝了关灯或 Flash 保存操作。");
            }, true);
        }

        public Task<LightingResult> ReleaseAsync()
        {
            if (disposed)
                return Task.FromResult(LightingResult.Ok("灯控已经释放。"));
            queue.CancelAll();
            return queue.Enqueue(async token =>
            {
                bool success = await hardware.CloseAsync().ConfigureAwait(false);
                return success ? LightingResult.Ok("MCU 灯控句柄已释放。") : LightingResult.Fail("MCU 灯控句柄释放失败。");
            });
        }

        private static async Task<bool> ExecuteWithRetry(Func<CancellationToken, Task<bool>> operation, CancellationToken token)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (await operation(token).ConfigureAwait(false))
                    return true;
                if (attempt == 0)
                    await Task.Delay(100, token).ConfigureAwait(false);
            }
            return false;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            try
            {
                ReleaseAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.Info("[WARN] 逐键灯控释放失败：" + ex.Message);
            }
            disposed = true;
            if (ownsQueue)
                queue.Dispose();
        }
    }
}
