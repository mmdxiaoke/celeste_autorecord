# CelesteAutoRecord 宣传视频 V2

50 秒，1920×1080，60 fps。以连续游戏实录为主，保留少量主要文字；开场采用暖白与珊瑚红，实录展现冰蓝游戏场景，收尾使用深酒红与紫色。

当前配音版：`outputs/scripted-voice/CelesteAutoRecord-promo-new-script.mp4`。

素材来自用户指定的 `几禾遗迹 Normal_20261011_233942_47bbb543_partial.mkv`，选取 03:22–05:28，按 3 倍速处理。清掉检测出的两处黑屏和各一帧边界，保留原素材路线顺序；没有修改原录像。准备后的实录为 41.817 秒，置于一条连续的视频轨上，中段约 19 秒没有功能文字遮挡。

主要信息：自动保留成功片段；保存退出后续录；通关后后台自动成片；Ctrl + O 开始录制。不将 partial 素材描述为没有跳过路线的整图通关。

动画包括透视画框、遮罩文字、圆形开窗与推镜、短标题滑动揭露、斜切收尾，以及品牌录制标记的旋转与缩放。当前旁白由 gpt-sovits-narrate 使用 Goldenglow 模型生成，参考 `goldenglow1.wav` 及其配套中文台词。正式配音缩短过长停顿并统一响度，保持说话音调；视频画面和转场沿用 V2。

当前台词严格采用用户提供的五行原文，保存于 `outputs/scripted-voice/narration-text.txt`。中文段落使用 `all_zh`；OBS 的 O、B、S 分别使用 `en`，英文名称 `Celeste auto record` 也使用 `en`，参考台词语言为中文。没有改写文字，最后保留“精彩交给她！”。

连续旁白在 `outputs/scripted-voice/Goldenglow-scripted-narration.wav`；适配视频时间线的配音在 `outputs/scripted-voice/Goldenglow-scripted-narration-50s.wav`；独立字幕在 `outputs/scripted-voice/CelesteAutoRecord-scripted-voice.srt`。完整字幕不烧录在游戏画面上，以免遮挡实录。之前的视频和配音均保留。

配乐为本地制作的原创和弦、合成器节奏及轻柔转场声；旁白出现时配乐自动降低音量。没有使用录制素材中的麦克风声音或游戏原声。中文字体使用 Windows 自带 Microsoft YaHei，英文与快捷键使用 Consolas。

## 编辑与导出

`index.html` 是当前 V2 HyperFrames 视频工程，已换用用户原文的 Goldenglow 配音。`DESIGN.md` 记录配色、字体和动画规则；实录及图片资源以 `assets/v2-` 开头，当前旁白与配乐以 `assets/scripted-voice-` 开头，GSAP 在 `index.html` 中。

需要 Node.js 22 或更新版本、FFmpeg，以及 HyperFrames 渲染浏览器。当前工程固定使用 HyperFrames 0.8.149。

```powershell
npm run check
npx --yes hyperframes@0.8.149 preview --background
npm run render -- --output outputs/scripted-voice/CelesteAutoRecord-promo-render.mp4 --fps 60 --quality high --workers 3
```

## 检查记录

HyperFrames 完整检查通过：静态规则、运行时、布局、动画均无错误和警告，9 项主要文字对比度检查通过。倍速素材的黑屏检查未再检出黑屏。

动画检查中的相交提示对应刻意叠放的画框、背景环、遮罩容器与文字。画面外元素是延伸至边缘之外的背景色块及收尾光带；慢速动画是收尾的环形动线与光带。中段的动画空档为刻意留给连续实录的观看时间，不添加多余动效。

旧版成片与旧版工程压缩包保留在 `outputs/` 中。

V2 工程压缩包包含正式素材、旁白、配乐与独立字幕；成片 MP4 单独交付。
