import { useEffect, useRef, useState } from 'react';
import { ChevronUp, Download, RefreshCw } from 'lucide-react';
import { Modal } from './Modal';
import { Markdown } from '../lib/markdown';
import { formatBytes } from '../lib/format';
import { useUpdate } from '../lib/updater';

/**
 * 更新弹窗：公告 + 通道测速选择 + 下载进度。
 * 侧边栏只放一张简洁卡片，细节都收在这里；
 * 通道列表像纸片一样从选择行向上抽出，覆盖在公告之上、不推动弹窗布局。
 */
export function UpdateDialog() {
  const {
    state,
    dialogOpen,
    closeDialog,
    channel,
    setChannel,
    probe,
    download,
    install,
    openDownloadPage,
    appVersion,
  } = useUpdate();
  const [pickerOpen, setPickerOpen] = useState(false);
  const pickerRef = useRef<HTMLDivElement>(null);

  // 弹窗关了就把纸片一起收掉，下次打开从干净状态开始
  useEffect(() => {
    if (!dialogOpen) setPickerOpen(false);
  }, [dialogOpen]);

  // 点纸片与选择行之外的地方收起；capture 阶段监听，避免被弹窗的 stopPropagation 吃掉
  useEffect(() => {
    if (!pickerOpen) return;
    const onDown = (event: MouseEvent) => {
      if (!pickerRef.current?.contains(event.target as Node)) setPickerOpen(false);
    };
    document.addEventListener('mousedown', onDown, true);
    return () => document.removeEventListener('mousedown', onDown, true);
  }, [pickerOpen]);

  const ordered = state.mirrors
    ? [...state.mirrors].sort((a, b) => Number(b.ok) - Number(a.ok) || b.speed - a.speed)
    : undefined;
  const explicit = channel !== 'auto' ? channel : undefined;
  const chosen = ordered?.find((mirror) => mirror.id === explicit);
  const available = state.phase === 'available';
  const failed = state.phase === 'error';
  const downloading = state.phase === 'downloading';
  const downloaded = state.phase === 'downloaded';
  const percent = Math.min(100, state.percent ?? 0);

  const pickable = available || failed;
  const channelName = (id: string, name: string) => (id === 'direct' ? 'GitHub 直连' : name);
  const speedText = (ok: boolean, speed: number) =>
    ok ? (speed > 0 ? `${formatBytes(speed)}/s` : '极慢') : '不可用';

  const footer = downloaded ? (
    <>
      <button type="button" className="btn" onClick={install}>
        <Download size={15} />
        安装并重启
      </button>
      <button type="button" className="btn btn--ghost" onClick={openDownloadPage}>
        发布页
      </button>
    </>
  ) : pickable ? (
    <>
      {explicit ? (
        <button type="button" className="btn" onClick={download}>
          <Download size={15} />
          {failed ? '重试下载' : `下载 v${state.version}`}
        </button>
      ) : (
        <span className="update-dialog__hint">选择下载通道后开始下载</span>
      )}
      <button type="button" className="btn btn--ghost" onClick={openDownloadPage}>
        发布页
      </button>
    </>
  ) : undefined;

  return (
    <>
      <Modal
        title={downloaded ? `v${state.version} 已就绪` : `发现新版本 v${state.version ?? ''}`}
        open={dialogOpen}
        onClose={closeDialog}
        width={500}
        footer={footer}
      >
        <div className="update-dialog">
          <div className="update-dialog__meta">
            当前 v{appVersion}
            {state.size ? ` · 新版本安装包 ${formatBytes(state.size)}` : ''}
          </div>

          {downloading && (
            <div className="update-dialog__progress">
              <div className="update-card__bar">
                <i style={{ width: `${percent}%` }} />
              </div>
              <div className="update-card__meta update-card__meta--nums">
                正在下载 {percent.toFixed(1)}% · {formatBytes(state.transferred)} / {formatBytes(state.total)}
                {state.bytesPerSecond ? ` · ${formatBytes(state.bytesPerSecond)}/s` : ''}
              </div>
            </div>
          )}

          {downloaded && (
            <div className="update-dialog__done">安装包已下载并校验通过，点「安装并重启」启动安装向导。</div>
          )}

          {failed && (
            <div className="update-dialog__error" title={state.message}>
              {state.message ?? '更新失败，请重试'}
            </div>
          )}

          <section className="update-dialog__section">
            <div className="update-dialog__label">更新公告</div>
            <Markdown text={state.releaseNotes} />
          </section>

          {!downloaded && (
            <section className="update-dialog__section">
              <div className="update-dialog__label">
                <span>下载通道</span>
                <button
                  type="button"
                  className="update-dialog__reprobe"
                  disabled={state.probing}
                  onClick={probe}
                  title="重新测速所有下载通道"
                >
                  <RefreshCw size={12} className={state.probing ? 'spin' : undefined} />
                  {state.probing ? '测速中…' : '重新测速'}
                </button>
              </div>
              <div className="update-channel-picker" ref={pickerRef}>
                <button
                  type="button"
                  className={`update-channel-pick${chosen ? ' is-chosen' : ''}${pickerOpen ? ' is-open' : ''}`}
                  disabled={ordered === undefined}
                  onClick={() => setPickerOpen((open) => !open)}
                  aria-expanded={pickerOpen}
                >
                  <span className="update-channel-pick__name">
                    {ordered === undefined
                      ? '正在测速各下载通道…'
                      : chosen
                        ? channelName(chosen.id, chosen.name)
                        : '选择下载通道'}
                  </span>
                  {chosen && <span className="update-channel-pick__speed">{speedText(chosen.ok, chosen.speed)}</span>}
                  <ChevronUp size={15} className="update-channel-pick__chevron" />
                </button>

                {pickerOpen && ordered && (
                  <div className="update-channel-sheet" role="listbox" aria-label="选择下载通道">
                    <div className="update-channel-sheet__head">
                      <span>选择下载通道</span>
                      <span className="update-channel-sheet__hint">按测速结果排序</span>
                    </div>
                    <div className="update-card__channels">
                      {ordered.map((mirror) => (
                        <button
                          key={mirror.id}
                          type="button"
                          role="option"
                          aria-selected={explicit === mirror.id}
                          className={`update-channel${explicit === mirror.id ? ' is-active' : ''}`}
                          disabled={downloading}
                          onClick={() => {
                            setChannel(mirror.id);
                            setPickerOpen(false);
                          }}
                          title={mirror.ok ? `走 ${mirror.name} 下载` : `测速未通过，仍可尝试走 ${mirror.name} 下载`}
                        >
                          <span className="update-channel__name">{channelName(mirror.id, mirror.name)}</span>
                          <span className="update-channel__speed">{speedText(mirror.ok, mirror.speed)}</span>
                        </button>
                      ))}
                    </div>
                  </div>
                )}
              </div>
            </section>
          )}
        </div>
      </Modal>
    </>
  );
}
