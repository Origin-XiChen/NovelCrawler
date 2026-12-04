import { Fragment, type ReactNode } from 'react';
import { Browser } from '@capacitor/browser';
import { IS_NATIVE } from './native';

/**
 * 极简 Markdown 渲染：只覆盖发布公告常见语法
 * （标题 / 列表 / 粗体 / 行内代码 / 链接 / 引用 / 分割线）。
 * 先转义 HTML 再解析，不引入第三方依赖。
 */

function escapeHtml(text: string): string {
  return text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;');
}

function renderInline(text: string, keyPrefix: string): ReactNode[] {
  const nodes: ReactNode[] = [];
  const pattern = /(\*\*[^*]+\*\*|`[^`]+`|\[[^\]]+\]\(([^)\s]+)\))/g;
  let last = 0;
  let match: RegExpExecArray | null;
  let index = 0;
  while ((match = pattern.exec(text)) !== null) {
    if (match.index > last) nodes.push(text.slice(last, match.index));
    const token = match[0];
    const key = `${keyPrefix}-i${index++}`;
    if (token.startsWith('**')) {
      nodes.push(<strong key={key}>{token.slice(2, -2)}</strong>);
    } else if (token.startsWith('`')) {
      nodes.push(<code key={key}>{token.slice(1, -1)}</code>);
    } else {
      const label = token.slice(1, token.indexOf(']'));
      const href = match[2] || '';
      // 公告来自外网数据：只认 http(s)，挡住 javascript: 之类的伪协议
      if (!/^https?:\/\//i.test(href)) {
        nodes.push(token);
      } else {
        const open = (event: React.MouseEvent) => {
          event.preventDefault();
          if (IS_NATIVE) void Browser.open({ url: href });
          else window.open(href, '_blank', 'noopener,noreferrer');
        };
        nodes.push(
          <a key={key} href={href} onClick={open}>
            {label}
          </a>,
        );
      }
    }
    last = match.index + token.length;
  }
  if (last < text.length) nodes.push(text.slice(last));
  return nodes;
}

export function Markdown({ text }: { text?: string }) {
  if (!text || !text.trim()) {
    return <p className="md-empty">本次发布没有附公告。</p>;
  }

  const lines = escapeHtml(text).replace(/\r\n?/g, '\n').split('\n');
  const blocks: ReactNode[] = [];
  let paragraph: string[] = [];
  let list: { ordered: boolean; items: string[] } | null = null;

  const flushParagraph = () => {
    if (paragraph.length === 0) return;
    const key = `p-${blocks.length}`;
    blocks.push(<p key={key}>{renderInline(paragraph.join(' '), key)}</p>);
    paragraph = [];
  };
  const flushList = () => {
    if (!list) return;
    const key = `l-${blocks.length}`;
    const items = list.items.map((item, i) => (
      <li key={`${key}-${i}`}>{renderInline(item, `${key}-${i}`)}</li>
    ));
    blocks.push(list.ordered ? <ol key={key}>{items}</ol> : <ul key={key}>{items}</ul>);
    list = null;
  };
  const flushAll = () => {
    flushParagraph();
    flushList();
  };

  for (const rawLine of lines) {
    const line = rawLine.trimEnd();
    const trimmed = line.trim();
    if (!trimmed) {
      flushAll();
      continue;
    }

    const heading = trimmed.match(/^(#{1,4})\s+(.*)$/);
    if (heading) {
      flushAll();
      const key = `h-${blocks.length}`;
      const content = renderInline(heading[2], key);
      // 公告标题从 h3 起：#/## → h3，###/#### → h4
      blocks.push(
        heading[1].length <= 2 ? <h3 key={key}>{content}</h3> : <h4 key={key}>{content}</h4>,
      );
      continue;
    }

    if (/^(-{3,}|\*{3,})$/.test(trimmed)) {
      flushAll();
      blocks.push(<hr key={`hr-${blocks.length}`} />);
      continue;
    }

    if (/^(?:&gt;|>)\s?/.test(trimmed)) {
      flushAll();
      const key = `q-${blocks.length}`;
      // 文本已先做 HTML 转义，引用符号可能是 &gt;
      blocks.push(
        <blockquote key={key}>
          {renderInline(trimmed.replace(/^(?:&gt;|>)\s?/, ''), key)}
        </blockquote>,
      );
      continue;
    }

    const bullet = trimmed.match(/^[-*]\s+(.*)$/);
    if (bullet) {
      flushParagraph();
      if (!list || list.ordered) {
        flushList();
        list = { ordered: false, items: [] };
      }
      list.items.push(bullet[1]);
      continue;
    }

    const ordered = trimmed.match(/^\d+[.)]\s+(.*)$/);
    if (ordered) {
      flushParagraph();
      if (!list || !list.ordered) {
        flushList();
        list = { ordered: true, items: [] };
      }
      list.items.push(ordered[1]);
      continue;
    }

    flushList();
    paragraph.push(trimmed);
  }

  flushAll();
  return <div className="md">{blocks.map((block, i) => <Fragment key={i}>{block}</Fragment>)}</div>;
}
