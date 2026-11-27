import { useMessage } from 'naive-ui';

/**
 * 剪贴板复制组合式函数：
 * 优先使用现代 navigator.clipboard API，在非 HTTPS 内网 IP 访问受限时优雅降级为隐藏 textarea 选中复制，
 * 并统一通过 Naive UI 消息条给出简洁中文反馈。
 */
export function useClipboard() {
  const message = useMessage();

  async function copyText(text: string, successLabel = '已复制到剪贴板'): Promise<boolean> {
    if (!text) {
      message.warning('没有可复制的内容');
      return false;
    }

    try {
      if (navigator.clipboard && window.isSecureContext) {
        await navigator.clipboard.writeText(text);
      } else {
        const textarea = document.createElement('textarea');
        textarea.value = text;
        textarea.setAttribute('readonly', '');
        textarea.style.position = 'fixed';
        textarea.style.opacity = '0';
        document.body.appendChild(textarea);
        textarea.select();
        const copied = document.execCommand('copy');
        document.body.removeChild(textarea);
        if (!copied) {
          throw new Error('execCommand copy failed');
        }
      }
      message.success(successLabel);
      return true;
    } catch {
      message.error('复制失败，请手动选中复制');
      return false;
    }
  }

  return {
    copyText,
  };
}
