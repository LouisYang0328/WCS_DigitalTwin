// 保证一次启动、按依赖顺序加载；失败时停在出错模块，避免执行下游脚本。
export function createEngineLoader({ afterPaint, scripts, inject, ready }) {
  let pending;
  return () => {
    if (!pending) {
      pending = (async () => {
        await afterPaint();
        for (const src of scripts()) await inject(src);
        if (!ready()) throw new Error('三维引擎未完成初始化');
      })();
    }
    return pending;
  };
}
