import { onUnmounted, ref } from 'vue';

export interface AdaptivePollingOptions {
  /** 标签页前台可见时的轮询间隔（毫秒），默认 2000ms */
  visibleIntervalMs?: number;
  /** 标签页切到后台隐藏时的降频间隔（毫秒），默认 6000ms */
  hiddenIntervalMs?: number;
  /** 是否在调用 start() 后立即执行一次拉取，默认 true */
  immediate?: boolean;
}

/**
 * 串行自适应轮询组合式函数：
 * 采用 setTimeout 串行调度而非 setInterval，确保上一次网络请求完全返回后再计时下一次，
 * 避免后端响应变慢时并发请求雪崩；当页面退居后台（document.hidden）时自动降频以节约带宽。
 */
export function useAdaptivePolling(
  task: () => Promise<void> | void,
  options: AdaptivePollingOptions = {},
) {
  const visibleIntervalMs = options.visibleIntervalMs ?? 2000;
  const hiddenIntervalMs = options.hiddenIntervalMs ?? 6000;
  const immediate = options.immediate ?? true;

  const isPolling = ref(false);
  let timerId: number | null = null;
  let stopped = true;
  let running = false;

  function clearTimer() {
    if (timerId !== null) {
      window.clearTimeout(timerId);
      timerId = null;
    }
  }

  function nextDelay(): number {
    return document.hidden ? hiddenIntervalMs : visibleIntervalMs;
  }

  function scheduleNext() {
    if (stopped) {
      return;
    }
    clearTimer();
    timerId = window.setTimeout(() => {
      void tick();
    }, nextDelay());
  }

  async function tick() {
    if (stopped || running) {
      return;
    }
    running = true;
    try {
      await task();
    } finally {
      running = false;
      // 任务执行期间可能已在回调内调用 stop()（例如轮询检测到运行进入终态），此处必须复检 stopped。
      if (!stopped) {
        scheduleNext();
      }
    }
  }

  function handleVisibilityChange() {
    if (stopped) {
      return;
    }
    // 用户切回前台时立即加速刷新一次，消除最长 6s 的视觉延迟。
    if (!document.hidden && !running) {
      clearTimer();
      void tick();
    }
  }

  /** 启动自适应轮询 */
  function start() {
    if (!stopped) {
      return;
    }
    stopped = false;
    isPolling.value = true;
    document.addEventListener('visibilitychange', handleVisibilityChange);
    if (immediate) {
      void tick();
    } else {
      scheduleNext();
    }
  }

  /** 立即停止轮询并清理定时器和可见性监听 */
  function stop() {
    stopped = true;
    isPolling.value = false;
    clearTimer();
    document.removeEventListener('visibilitychange', handleVisibilityChange);
  }

  onUnmounted(() => {
    stop();
  });

  return {
    isPolling,
    start,
    stop,
  };
}
