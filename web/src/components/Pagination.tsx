import { ChevronLeft, ChevronRight } from 'lucide-react';

interface PaginationProps {
  page: number;
  pages: number;
  onChange: (page: number) => void;
  total?: number;
}

/** 通用列表分页条:页数少时全部展示,多时只显示当前页附近。 */
export function Pagination({ page, pages, onChange, total }: PaginationProps) {
  if (pages <= 1) return null;
  const current = Math.min(Math.max(1, page), pages);
  const start = Math.max(1, Math.min(current - 2, pages - 4));
  const end = Math.min(pages, start + 4);
  const numbers: number[] = [];
  for (let i = start; i <= end; i += 1) numbers.push(i);

  return (
    <nav className="pager" aria-label="分页">
      <button
        type="button"
        className="btn btn--ghost btn--sm"
        onClick={() => onChange(current - 1)}
        disabled={current <= 1}
      >
        <ChevronLeft size={14} />
        上一页
      </button>
      <div className="pager__nums">
        {numbers.map((num) => (
          <button
            key={num}
            type="button"
            className={`pager__num${num === current ? ' is-on' : ''}`}
            onClick={() => onChange(num)}
            aria-current={num === current ? 'page' : undefined}
          >
            {num}
          </button>
        ))}
      </div>
      <button
        type="button"
        className="btn btn--ghost btn--sm"
        onClick={() => onChange(current + 1)}
        disabled={current >= pages}
      >
        下一页
        <ChevronRight size={14} />
      </button>
      {typeof total === 'number' ? <span className="pager__total">共 {total} 条</span> : null}
    </nav>
  );
}
