// andEmuera: Emuera.Core を外部 (TestHarness / Android アプリ) から使うための公開ファサード。
//
// 上流の EmueraConsole は internal なので、起動手順をここに閉じ込めて公開 API だけを見せる。
// 起動シーケンスは上流 Program.Main + MainWindow のコンストラクタ + EmueraConsole.Initialize を踏襲する。

using MinorShift.Emuera.Forms;
using MinorShift.Emuera.GameView;
using MinorShift.Emuera.Runtime.Config;
using MinorShift.Emuera.Runtime.Config.JSON;
using MinorShift.Emuera.Runtime.Utils.EvilMask;
using MinorShift.Emuera.Runtime.Utils;
using MinorShift.Emuera.UI.Game;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MinorShift.Emuera.Api
{
	/// <summary>実行側が待っている入力の種類。</summary>
	public enum EmueraInputMode
	{
		/// <summary>入力待ちではない。</summary>
		None,
		/// <summary>Enter か画面タップを待っている。</summary>
		EnterKey,
		/// <summary>整数値を待っている。</summary>
		Integer,
		/// <summary>文字列を待っている。</summary>
		String,
		/// <summary>整数・文字列どちらでもよい。</summary>
		Any,
		/// <summary>強制待ち (INPUT の待機)。入力そのものを受け付けない。</summary>
		Void,
	}

	/// <summary>
	/// タップ / クリックが実行側にどう扱われたか。
	///
	/// 画面は 1 枚の画像が貼り替わるだけなので、何も起きなかったときに
	/// 「押せていない」のか「処理待ち」なのかが利用者から見分けられない。
	/// 判断材料は <see cref="Forms.MainWindow.HandleClick"/> の分岐がすべて持っているので、
	/// それをそのまま外へ出す。
	/// </summary>
	public enum EmueraTapResult
	{
		/// <summary>入力が実行側に渡った。</summary>
		Accepted,
		/// <summary>入力待ちではあるが、タップ位置に選択肢が無かった。</summary>
		NoTarget,
		/// <summary>バックログを遡っていたので、最新行へ戻しただけ。</summary>
		Backlog,
		/// <summary>スクリプト実行中なので捨てられた。</summary>
		Busy,
		/// <summary>マウス操作が無効化されている (emuera.config)。</summary>
		Disabled,
	}

	/// <summary>
	/// PNG の行フィルタ。可逆なので出力画素は変わらず、速度と大きさだけが変わる。
	/// SkiaSharp の型を外へ出さないための写し。
	/// </summary>
	public enum PngFilterMode
	{
		/// <summary>フィルタを使わない (最速)。</summary>
		NoFilters,
		/// <summary>無変換フィルタのみ。</summary>
		None,
		/// <summary>左の画素との差分のみ。文字の多い行に効く。</summary>
		Sub,
		/// <summary>上の行との差分のみ。背景が平坦な画面に効く。</summary>
		Up,
		/// <summary>平均フィルタのみ。</summary>
		Avg,
		/// <summary>Paeth フィルタのみ。</summary>
		Paeth,
		/// <summary>毎行すべてのフィルタを試す (Skia の既定。最小サイズ・最遅)。</summary>
		All,
	}

	public sealed class EmueraEngine : IDisposable
	{
		MainWindow window;
		EmueraConsole console;

		EmueraEngine() { }

		/// <summary>ゲームフォルダ (csv / erb を含むフォルダ)。</summary>
		public string GameDir { get; private set; }

		/// <summary>
		/// ゲームを読み込んで起動する。ERB / CSV のロードとタイトル処理までを行う。
		/// </summary>
		/// <param name="gameDir">csv / erb / resources を含むフォルダ</param>
		/// <param name="host">画面側への通知を受け取る実装</param>
		/// <param name="clientWidth">描画領域の幅 (ピクセル)</param>
		/// <param name="clientHeight">描画領域の高さ (ピクセル)</param>
		public static async Task<EmueraEngine> StartAsync(string gameDir, IWindowHost host, int clientWidth = 800, int clientHeight = 600, bool useConfigWidth = false)
		{
			ArgumentNullException.ThrowIfNull(gameDir);
			ArgumentNullException.ThrowIfNull(host);

			var engine = new EmueraEngine { GameDir = gameDir };

			Program.Initialize(gameDir);

			if (!Directory.Exists(Program.CsvDir))
				throw new DirectoryNotFoundException($"csv フォルダが見つかりません: {Program.CsvDir}");
			if (!Directory.Exists(Program.ErbDir))
				throw new DirectoryNotFoundException($"erb フォルダが見つかりません: {Program.ErbDir}");

			ConfigData.Instance.LoadConfig();
			// EraFlow legacy compatibility: old scripts can name subroutines after
			// expression functions introduced by EM+EE (for example @SAVETEXT).
			// Keep parsing strict; permit name overloading, never skip invalid lines.
			ConfigData.Instance.GetConfigItem(ConfigCode.AllowFunctionOverloading).SetValue(true);
			Config.SetConfig(ConfigData.Instance);
			JSONConfig.Load();

			Lang.LoadLanguageFiles();
			Lang.SetLanguage();

			// EE_フォントファイル対応: font フォルダの読み込みは Program.Initialize が済ませている。
			// Config を読んだ今なら、実際に使われるフォントが等幅かどうかを確かめられる
			// (画面へ出すのは接続後なので、ここでは判定して持たせるだけ)
			// 設定されたフォントが端末に無い場合、等幅の代替へ差し替える。
			// これをしないと中国語版の config（フォント名:黑体 など）で
			// 全文字が豆腐になる。
			var replacedFont = EnsureUsableFont();
			if (replacedFont != null)
				engine.FontReplacedFrom = replacedFont;

			engine.FontWarning = CheckMonospaced();

			// era のバリアントは emuera.config のウィンドウ幅を前提にレイアウトを組んでいる。
			// スマホの実ピクセル幅で描くと 1 行が入りきらないため、
			// 設定どおりの幅で描いて画面側で縮小表示させる (縦横比は端末に合わせる)。
			if (useConfigWidth && Config.WindowX > 0 && clientWidth > 0)
			{
				double aspect = (double)clientHeight / clientWidth;
				clientWidth = Config.WindowX;
				clientHeight = FitToLines((int)(clientWidth * aspect));
				engine.fixedWidth = clientWidth;
			}

			engine.window = new MainWindow(host);
			engine.window.SetClientSize(clientWidth, clientHeight);
			engine.console = new EmueraConsole(engine.window);
			engine.window.Console = engine.console;

			await engine.console.Initialize();

			return engine;
		}

		/// <summary>
		/// 等幅フォントが用意できていないときの警告文。問題なければ null。
		/// 呼び出し側 (Android / TestHarness) がログにも出す。
		/// </summary>
		public string FontWarning { get; private set; }

		/// <summary>
		/// 実際に使われるフォントが等幅かどうかを確かめる。
		///
		/// era のスクリプトは PRINTC / PRINTBUTTONC の桁揃えをエンジンに任せており、
		/// エンジンは半角スペースで詰めてから「実測幅が枠を超える間スペースを剥がす」で調整する
		/// (EmueraConsole.Print.cs の CreateTypeCString)。
		/// 比例フォントだとラベル自身が枠より広く、詰めたスペースが 1 つ残らず剥がされるため、
		/// 選択肢が横一列に繋がってしまう。崩れる条件はここで必ず捕まえられる。
		///
		/// 1 文字ずつだと切り上げ誤差が乗るので、まとめて測って比べる。
		/// </summary>
		/// <summary>
		/// emuera.config のフォント名が実在しない場合の受け皿。
		/// 中国語版の emuera.config は「黑体」のような Windows 限定の名前を
		/// 書いていることが多く、Android には入っていない。そのまま描くと
		/// 全部豆腐（□）になるので、似た等幅フォントへ差し替える。
		/// 戻り値は差し替えた場合の元の名前（ログ用）。差し替え不要なら null。
		/// </summary>
		public static string? EnsureUsableFont()
		{
			var configured = Config.FontName;
			if (string.IsNullOrWhiteSpace(configured))
				return null;

			// 実際に解決できるか
			var face = System.Drawing.FontResolver.Resolve(configured, FontStyle.Regular);
			bool resolved = face != null && !string.IsNullOrEmpty(face.FamilyName);

			// Resolve は見つからなくても既定フォントを返すことがあるので、
			// 家族名が要求と一致するかで判断する
			if (resolved && face!.FamilyName.Equals(configured, StringComparison.OrdinalIgnoreCase))
				return null;

			// 差し替え先の候補。等幅で CJK を持っているものを優先
			string[] candidates =
			[
				"Sarasa Mono CL", "Era Mono SC", "Sarasa Gothic CL",
				"Noto Sans Mono CJK SC", "Noto Sans CJK SC",
				"Droid Sans Mono", "BIZ UDGothic", "MS Gothic",
			];
			foreach (var name in candidates)
			{
				var t = System.Drawing.FontResolver.Resolve(name, FontStyle.Regular);
				if (t != null && t.FamilyName.Equals(name, StringComparison.OrdinalIgnoreCase))
				{
					// Config.FontName は読み取り専用なので ConfigData 経由で差し替える
					var item = ConfigData.Instance.GetConfigItem(ConfigCode.FontName);
					if (item != null) item.SetValue(name);
					Config.SetConfig(ConfigData.Instance);
					return configured;
				}
			}
			return null;
		}

		static string CheckMonospaced()
		{
			var font = Config.DefaultFont;
			if (font == null)
				return null;

			// 判定式は System.Drawing.FontMetrics に 1 本化してある。
			// フォントを選ぶ側 (Android の SetupFonts) と同じ基準で見るため
			if (System.Drawing.FontMetrics.IsMonospaced(font, out int half, out int latin, out int full))
				return null;
			if (half <= 0)
				return null;

			// 実測値も添える。「フォントは合っているのに等幅にならない」ときに
			// どの比が崩れているのかが分からないと、実機でしか切り分けられなくなる
			return $"等幅フォントが見つかりません (指定: {Config.FontName} / 実際: {font.FontFamily.Name} / {Config.FontSize}px" +
				$" — 半角スペース×32={half}px 半角M×32={latin}px 全角×16={full}px)。" +
				"選択肢の桁揃えが崩れます。ゲームフォルダの font/ を端末へコピーするか、" +
				"fonts/ フォルダに等幅フォント (BIZ UDGothic など) を置いてください。";
		}

		static int MeasureWidth(string text, System.Drawing.Font font)
			=> System.Windows.Forms.TextRenderer.MeasureText(text, font).Width;

		/// <summary>
		/// <see cref="InspectFonts"/> の結果。Config も EmueraConsole も internal なので、
		/// 外 (TestHarness) から検証するための窓口としてここに置く。
		/// </summary>
		public sealed class FontDiagnostics
		{
			/// <summary>emuera.config が指定しているフォント名。</summary>
			public string RequestedName { get; init; }
			/// <summary>実際に解決されたフォント名。</summary>
			public string ActualName { get; init; }
			public int FontSize { get; init; }

			/// <summary>半角スペース <see cref="SampleCount"/> 個ぶんの幅。</summary>
			public int SpaceWidth { get; init; }
			/// <summary>半角文字 (M) <see cref="SampleCount"/> 個ぶんの幅。</summary>
			public int LatinWidth { get; init; }
			/// <summary>全角スペース <see cref="SampleCount"/>/2 個ぶんの幅。</summary>
			public int FullWidth { get; init; }
			/// <summary>太字で測った半角文字ぶんの幅 (合成太字が送り幅を変えないことの確認)。</summary>
			public int BoldLatinWidth { get; init; }

			/// <summary>PRINTC の文字数設定。</summary>
			public int PrintCLength { get; init; }
			/// <summary>PRINTC が詰めた結果の幅 (ラベルごと)。</summary>
			public (string Label, int PaddedWidth, int SlotWidth)[] PrintCSamples { get; init; }

			public const int SampleCount = System.Drawing.FontMetrics.SampleCount;

			/// <summary>
			/// PRINTC の桁揃えが成立する条件。半角スペース・半角文字・全角の送り幅が
			/// 「1 : 1 : 2」になっていること。
			/// </summary>
			public bool IsMonospaced =>
				System.Drawing.FontMetrics.RatioOk(SpaceWidth, LatinWidth, FullWidth);

			/// <summary>太字にしても送り幅が変わらないこと (変わると桁が揃わない)。</summary>
			public bool BoldKeepsAdvance => Math.Abs(LatinWidth - BoldLatinWidth) <= 2;
		}

		/// <summary>
		/// 実際に使われるフォントの送り幅を調べる。PRINTC の桁揃えは
		/// 「半角スペース N 個の幅 = 半角文字 N 個の幅」に依存しているので、ここが崩れると表示が壊れる。
		/// </summary>
		/// <param name="gameDir">csv / erb / emuera.config を含むフォルダ</param>
		/// <param name="useGameFonts">ゲームフォルダの font/ を使うか (false で「入れ忘れた端末」を再現)</param>
		/// <param name="useSystemFonts">OS にインストールされたフォントを名前で引くか
		/// (false で「そのフォントが入っていない Android」を再現)</param>
		/// <param name="fallbackFontPath">
		/// 名前で引けなかったときの受け皿にするフォントファイル。
		/// 端末では <c>MainActivity.SetupFonts</c> が APK 同梱の BIZ UDGothic などをここに据えるため、
		/// これを渡さないと <b>font/ を同梱しないゲーム (eraTOWN 等) の実機の状態を再現できない</b>
		/// (PC の既定フォントに落ちてしまう)。
		/// </param>
		public static FontDiagnostics InspectFonts(string gameDir, bool useGameFonts = true, bool useSystemFonts = true,
			string fallbackFontPath = null)
		{
			ArgumentNullException.ThrowIfNull(gameDir);

			var previousFallback = System.Drawing.FontResolver.Fallback;
			System.Drawing.FontResolver.Clear();
			GlobalStatic.Pfc = new System.Drawing.Text.PrivateFontCollection();
			System.Drawing.FontResolver.UseSystemFonts = useSystemFonts;
			if (fallbackFontPath != null)
				System.Drawing.FontResolver.Fallback = SkiaSharp.SKTypeface.FromFile(fallbackFontPath)
					?? throw new FileNotFoundException("受け皿にするフォントを読めません", fallbackFontPath);

			Program.Initialize(gameDir);       // ここで font/ が登録される
			ConfigData.Instance.LoadConfig();

			if (!useGameFonts)
			{
				System.Drawing.FontResolver.Clear();
				GlobalStatic.Pfc = new System.Drawing.Text.PrivateFontCollection();
			}
			UI.FontFactory.ClearFont();        // 解決済みのフォントを捨てる

			int n = FontDiagnostics.SampleCount;
			var font = Config.DefaultFont;
			var bold = UI.FontFactory.GetFont("", System.Drawing.FontStyle.Bold) ?? font;

			var samples = new[] { "[101]次のキャラへ", "[130]画像フォルダ選択(2)", "[90]通常能力", "  " };
			var printC = new (string, int, int)[samples.Length];
			int slot = MeasureWidth(new string(' ', Config.PrintCLength), font);
			for (int i = 0; i < samples.Length; i++)
				printC[i] = (samples[i], SimulatePrintC(samples[i], font, slot), slot);

			try
			{
				return new FontDiagnostics
				{
					RequestedName = Config.FontName,
					ActualName = font?.FontFamily.Name,
					FontSize = Config.FontSize,
					SpaceWidth = MeasureWidth(new string(' ', n), font),
					LatinWidth = MeasureWidth(new string('M', n), font),
					FullWidth = MeasureWidth(new string('　', n / 2), font),
					BoldLatinWidth = MeasureWidth(new string('M', n), bold),
					PrintCLength = Config.PrintCLength,
					PrintCSamples = printC,
				};
			}
			finally
			{
				System.Drawing.FontResolver.UseSystemFonts = true;
				System.Drawing.FontResolver.Fallback = previousFallback;
			}
		}

		/// <summary>
		/// EmueraConsole.CreateTypeCString (private) と同じ手順で左詰めしたときの幅。
		/// 等幅なら PRINTCの文字数 ぶんの枠にぴたりと収まり、比例フォントだと
		/// 詰めたスペースが全部剥がされてラベル素の幅になる。
		/// </summary>
		static int SimulatePrintC(string label, System.Drawing.Font font, int slotWidth)
		{
			int length = System.Text.Encoding.GetEncoding("Shift-JIS").GetByteCount(label);
			string padded = label;
			if (length < Config.PrintCLength + 1)
				padded += new string(' ', Config.PrintCLength + 1 - length);
			int width = MeasureWidth(padded, font);
			while (width > slotWidth && padded.Length > 0 && padded[^1] == ' ')
			{
				padded = padded[..^1];
				width = MeasureWidth(padded, font);
			}
			return width;
		}

		/// <summary>
		/// そのゲームで実際に使われる本文フォントを解決して返す。
		/// <c>Config</c> が internal なので、グリフ欠けの調査 (TestHarness の
		/// <c>--selftest-glyph</c>) から本文フォントを触るための窓口。
		/// </summary>
		/// <param name="gameDir">csv / erb / emuera.config を含むフォルダ</param>
		/// <param name="useSystemFonts">OS にインストールされたフォントを名前で引くか
		/// (false で「そのフォントが入っていない Android」を再現)</param>
		/// <param name="fallbackFontPath">
		/// 名前で引けなかったときの受け皿にするフォントファイル。端末では
		/// <c>MainActivity.SetupFonts</c> が APK 同梱の BIZ UDGothic をここに据える。
		/// <see cref="InspectFonts"/> と違って受け皿は<b>戻さない</b> — 呼び出し側は
		/// 返ったフォントで測り続けるので、代替フェイスの解決もその構成のままでないと
		/// 実機を再現したことにならない。
		/// </param>
		public static System.Drawing.Font ResolveDefaultFont(string gameDir, bool useSystemFonts = true,
			string fallbackFontPath = null)
		{
			ArgumentNullException.ThrowIfNull(gameDir);

			System.Drawing.FontResolver.Clear();
			System.Drawing.GlyphFallback.Clear();
			GlobalStatic.Pfc = new System.Drawing.Text.PrivateFontCollection();
			System.Drawing.FontResolver.UseSystemFonts = useSystemFonts;
			if (fallbackFontPath != null)
				System.Drawing.FontResolver.Fallback = SkiaSharp.SKTypeface.FromFile(fallbackFontPath)
					?? throw new FileNotFoundException("受け皿にするフォントを読めません", fallbackFontPath);
			try
			{
				Program.Initialize(gameDir);       // ここで font/ が登録される
				ConfigData.Instance.LoadConfig();
				UI.FontFactory.ClearFont();        // 解決済みのフォントを捨てる
				return Config.DefaultFont;
			}
			finally
			{
				System.Drawing.FontResolver.UseSystemFonts = true;
			}
		}

		/// <summary>読み込みに失敗して停止しているか。</summary>
		public bool IsError => console != null && console.IsError;

		/// <summary>スクリプト実行中か (入力待ちでないか)。</summary>
		public bool IsInProcess => console != null && console.IsInProcess;

		/// <summary>入力欄の内容を確定して実行側に渡す。</summary>
		public EmueraTapResult SubmitInput(string text, bool skipMessage = false)
		{
			if (console == null)
				return EmueraTapResult.Busy;
			window.MarkDirty();
			window.TextBox.Text = text ?? string.Empty;
			return window.PressEnterKey(skipMessage, false);
		}

		/// <summary>
		/// タッチ位置をポインタ位置として控える。
		///
		/// 上流は MOUSEX/MOUSEY を Cursor.Position から、入力後のホバーし直しを
		/// Control.MousePosition から取る。Android には常駐のポインタが無いので、
		/// 最後に触った場所をポインタ位置として置いておく。
		/// これが無いと MOUSEX() が 0、MOUSEY() が -画面高 に張り付き、
		/// ポインタ位置に箱を出すゲームが画面の隅に描いてしまう
		/// (ShinEraTenseiP の INPUT_YN_POPUP がターンエンドの確認をこの形で出す)。
		/// </summary>
		static void SetPointer(System.Drawing.Point point)
		{
			System.Windows.Forms.Control.MousePosition = point;
			System.Windows.Forms.Cursor.Position = point;
		}

		/// <summary>画面のタップ / クリック。座標は描画領域内のピクセル。</summary>
		public EmueraTapResult Click(int x, int y, bool rightButton = false)
		{
			if (console == null)
				return EmueraTapResult.Busy;
			window.MarkDirty();
			var point = new System.Drawing.Point(x, y);
			// 選択中のボタンはポインタ位置で決まるので、先に移動させてから確定する
			SetPointer(point);
			console.MoveMouse(point);
			return window.HandleClick(point, rightButton
				? System.Windows.Forms.MouseButtons.Right
				: System.Windows.Forms.MouseButtons.Left);
		}

		/// <summary>
		/// ポインタ移動 (ボタンのフォーカス表示を更新する)。
		/// 戻り値は上流と同じ「この後で再描画が必要かどうか」。
		/// </summary>
		public bool MoveMouse(int x, int y)
		{
			if (console == null)
				return false;
			SetPointer(new System.Drawing.Point(x, y));
			if (!console.MoveMouse(new System.Drawing.Point(x, y)))
				return false;
			window.MarkDirty();
			return true;
		}

		/// <summary>ホイール / フリックによるスクロール。delta は WinForms と同じく 120 単位。</summary>
		/// <remarks>
		/// これは <c>INPUTMOUSEKEY</c> 待ちにホイール量を渡す経路。
		/// 通常のバックログ送りは <see cref="ScrollLines"/> を使う。
		/// </remarks>
		public void Scroll(int x, int y, int delta)
		{
			if (console == null)
				return;
			window.MarkDirty();
			SetPointer(new System.Drawing.Point(x, y));
			console.MouseWheel(new System.Drawing.Point(x, y), delta);
		}

		/// <summary>1 行の高さ (ピクセル)。画面側がフリック量を行数へ換算するのに使う。</summary>
		/// <summary>設定フォントが使えず代替へ差し替えた場合、元の名前が入る。</summary>
		public string? FontReplacedFrom { get; private set; }

		public int LineHeight => Config.LineHeight;

		/// <summary>描画のスーパーサンプリング倍率 (画面側の座標換算に使う)。</summary>
		public double SuperSample => Config.SuperSample;

		/// <summary>
		/// ログの現在位置と総行数。<c>Value == Max</c> なら最新行を表示している。
		/// 単位は表示行で、EmueraConsole が描画のたびに更新する。
		/// </summary>
		public (int Value, int Max) ScrollState
			=> window == null ? (0, 0) : (window.ScrollBar.Value, window.ScrollBar.Maximum);

		/// <summary>
		/// バックログを行単位で送る。正の値で過去へ、負の値で最新へ向かう。
		/// 何か起きたら true (端に達していて動かなかったときは false)。
		///
		/// 上流はこの処理を MainWindow のホイールハンドラに持っており、
		/// EmueraConsole.MouseWheel は INPUTMOUSEKEY 待ちのときしか反応しない。
		/// </summary>
		public bool ScrollLines(int lines, int x = 0, int y = 0)
		{
			if (console == null || window == null || lines == 0)
				return false;

			// INPUTMOUSEKEY 待ちのときはホイールとして実行側に渡す (上流と同じ扱い)。
			// 過去へ遡る向きが WinForms のホイール上回転 (delta 正) にあたる
			if (console.IsWaitingPrimitive)
			{
				console.MouseWheel(new System.Drawing.Point(x, y), lines > 0 ? 120 : -120);
				return true;
			}

			var bar = window.ScrollBar;
			if (!bar.Enabled || bar.Maximum <= bar.Minimum)
				return false;

			// 過去へ遡る = Value を減らす。画面側は「上フリックで過去へ」を正で送ってくる
			int value = Math.Clamp(bar.Value - lines, bar.Minimum, bar.Maximum);
			if (value == bar.Value)
				return false;

			bar.Value = value;
			// RefreshStrings は msPerFrame 未満の再描画を握り潰すので、スクロールは常に force する
			console.RefreshStrings(true);
			return true;
		}

		/// <summary>最新行まで戻す。動いたら true。</summary>
		public bool ScrollToLatest() => window != null && window.ReturnToLatestLine();

		/// <summary>メッセージ待ちを進める (Enter 相当)。</summary>
		public EmueraTapResult PressEnter(bool skipMessage = false)
		{
			if (window == null)
				return EmueraTapResult.Busy;
			window.MarkDirty();
			return window.PressEnterKey(skipMessage, false);
		}

		/// <summary>
		/// 右クリック相当。操作バーの「スキップ」ボタン用。
		///
		/// Windows の右クリックは「カーソルがある場所で右ボタンを押す」なので、
		/// ボタン自身は座標を持たなくても、最後に触った位置 (SetPointer が控えている
		/// Cursor.Position) で押したことにすれば画面の長押しと同じ結果になる。
		/// 選択肢の上にポインタが残っていればその選択肢への右クリックになり、
		/// INPUTMOUSEKEY 待ちでも上流と同じくポインタ位置が入力値になる。
		/// </summary>
		public EmueraTapResult MessageSkip()
		{
			if (console == null)
				return EmueraTapResult.Busy;
			var pointer = System.Windows.Forms.Cursor.Position;
			return Click(pointer.X, pointer.Y, rightButton: true);
		}

		/// <summary>現在の画面サイズ。</summary>
		public System.Drawing.Size ClientSize => window?.GetWindowSize() ?? System.Drawing.Size.Empty;

		/// <summary>
		/// いま何の入力を待っているか。画面側はこれを見て、数値入力なら
		/// テンキーを出す・全角数字を半角に直すといった対応ができる。
		/// </summary>
		public bool IsSingleInput => console?.IsWaintingOnePhrase == true;
		public EmueraInputMode InputMode
		{
			get
			{
				var req = console?.inputReq;
				if (req == null)
					return EmueraInputMode.None;
				return req.InputType switch
				{
					Runtime.InputType.IntValue or Runtime.InputType.IntButton => EmueraInputMode.Integer,
					Runtime.InputType.StrValue or Runtime.InputType.StrButton => EmueraInputMode.String,
					Runtime.InputType.AnyValue => EmueraInputMode.Any,
					Runtime.InputType.EnterKey or Runtime.InputType.AnyKey => EmueraInputMode.EnterKey,
					Runtime.InputType.Void => EmueraInputMode.Void,
					_ => EmueraInputMode.None,
				};
			}
		}

		/// <summary><c>INPUTMOUSEKEY</c> 待ちか (画面のどこを押したかがそのまま入力値になる)。</summary>
		public bool IsWaitingMouse => console != null && console.IsWaitingPrimitive;

		/// <summary>マウス操作が有効か (emuera.config の UseMouse)。false なら画面タップは一切効かない。</summary>
		public static bool UseMouse => Config.UseMouse;

		/// <summary>
		/// いま選べる選択肢の数。0 なら「画面のどこを押しても選べない = 入力欄が要る」。
		///
		/// 上流の EmueraConsole が入力値からボタンを探すとき
		/// (EmueraConsole.cs の InputInteger 経路) と同じ手順を踏む。
		/// 表示行を後ろから見て、最新世代のボタンだけを数える。
		/// 世代の違うボタン (= もう選べない) に当たったらそこで打ち切れるので、
		/// 走査量は「いま出ている選択肢の数」で頭打ちになる。
		/// </summary>
		public object[] GetSelectableChoices()
		{
			if (console == null) return [];
			long gen = console.LastButtonGeneration;
			var result = new List<object>();
			foreach (var (b, _) in CollectButtons(gen, visibleOnly: false))
				result.Add(new { text = b.ToString(), value = b.IsInteger ? b.Input.ToString(System.Globalization.CultureInfo.InvariantCulture) : b.Inputs });
			return result.ToArray();
		}

		/// <summary>
		/// ボタンを (ボタン, 画面上の矩形) で列挙する。
		///
		/// 上流の TestChildHitbox と同じく div の子行も辿る。座標は描画バッファと
		/// 同じ左上原点。visibleOnly のときは、画面内かつ親 div の
		/// クリップ/当たり判定の内側にあるボタンだけを返す (矩形も見える範囲に収める)。
		/// visibleOnly が false のときは上流の BINPUT/BINPUTS の検索と同じく
		/// 全表示行を辿り、画面外のボタンも含める (数字入力で選ぶ対象の一覧)。
		/// </summary>
		List<(ConsoleButtonString Button, Rectangle Rect)> CollectButtons(long gen, bool visibleOnly)
		{
			var result = new List<(ConsoleButtonString, Rectangle)>();
			var lines = console?.DisplayLineList;
			if (lines == null) return result;
			int lineH = Config.LineHeight > 0 ? Config.LineHeight : 24;
			int clientH = ClientSize.Height;
			int scrollBottom = ScrollState.Value - 1;
			if (scrollBottom < 0) scrollBottom = lines.Count - 1;
			if (scrollBottom > lines.Count - 1) scrollBottom = lines.Count - 1;

			var seen = new HashSet<ConsoleButtonString>();
			int top = 0;
			int bottom = lines.Count - 1;
			if (visibleOnly)
			{
				top = Math.Max(0, scrollBottom - (clientH / lineH + 1));
				bottom = scrollBottom;
			}
			Rectangle? clip = visibleOnly ? new Rectangle(0, 0, ClientSize.Width, clientH) : null;
			for (int i = top; i <= bottom && i < lines.Count; i++)
			{
				int y = clientH - lineH - (scrollBottom - i) * lineH;
				AddButtonsFromLine(lines[i], y, gen, result, seen, lineH, clientH, clip, visibleOnly);
			}

			if (!visibleOnly)
				return result;

			// 行の外へはみ出した div は上流の EscapedParts に載る。ここを辿らないと
			// 長い一覧 (メンバー編成など) で画面内にあるのに一覧に出ない。
			int correction = console!.GetLineNo > Config.MaxLog ? console.GetLineNo - Config.MaxLog : 0;
			foreach (var part in console.EscapedParts?.Values.SelectMany(v => v) ?? [])
			{
				if (part is not ConsoleDivPart div) continue;
				var parentLine = div.Parent?.ParentLine;
				if (parentLine == null) continue;
				int lineY = clientH - lineH + (parentLine.LineNo - correction - scrollBottom) * lineH;
				AddButtonsFromDiv(div, lineY, gen, result, seen, lineH, clientH, clip, visibleOnly);
			}
			return result;
		}

		/// <summary>1 行とその中の div を再帰的に辿って、現在の世代のボタンを集める。</summary>
		static void AddButtonsFromLine(ConsoleDisplayLine line, int lineY, long gen,
			List<(ConsoleButtonString Button, Rectangle Rect)> result,
			HashSet<ConsoleButtonString> seen, int lineH, int clientH, Rectangle? clip, bool visibleOnly)
		{
			if (line == null) return;
			foreach (var b in line.Buttons)
			{
				if (b == null) continue;
				bool isButton = b.IsButton && b.Generation == gen;
				Rectangle? rect = null;
				if (isButton)
				{
					rect = ButtonRectOf(b, lineY, lineH);
					// <button><div>…</div></button> の中身は、子ボタンでない部分が親ボタンの
					// 当たり判定になる (上流 TestChildHitbox の最後)。div の箱も矩形に含める
					if (b.StrArray != null)
						foreach (var part in b.StrArray)
							if (part is ConsoleDivPart div)
							{
								div.GetLayout(lineY, clientH, out var hitRect, out var divClip, out _);
								var bound = Rectangle.Intersect(hitRect, divClip);
								// EraFlow: div の箱全体をボタンに含めると、画像付き div が
								// 巨大なボタンになる。高さは最大 2 行に制限する。
								bound = new Rectangle(bound.X, bound.Y, bound.Width, Math.Min(bound.Height, 2 * lineH));
								rect = rect is Rectangle r ? Rectangle.Union(r, bound) : bound;
							}
				}
				// EraFlow: 最終的なボタン高さは最大 2 行まで。
				if (rect is Rectangle h && h.Height > 2 * lineH)
					rect = new Rectangle(h.X, h.Y, h.Width, 2 * lineH);
				if (visibleOnly)
				{
					rect = rect is Rectangle rr ? Rectangle.Intersect(rr, clip ?? Rectangle.Empty) : null;
					if (isButton && rect is Rectangle visible && visible.Width > 0 && visible.Height > 0 && seen.Add(b))
						result.Add((b, visible));
				}
				else if (isButton && seen.Add(b))
					result.Add((b, rect ?? Rectangle.Empty));
				if (b.StrArray == null) continue;
				foreach (var part in b.StrArray)
					if (part is ConsoleDivPart div)
						AddButtonsFromDiv(div, lineY, gen, result, seen, lineH, clientH, clip, visibleOnly);
			}
		}

		/// <summary>ボタン自身の縦範囲。文字は行頭から FontSize まで、画像などは部品の上下に従う。</summary>
		static Rectangle? ButtonRectOf(ConsoleButtonString b, int lineY, int lineH)
		{
			if (b.Width <= 0) return null;
			if (b.StrArray == null || b.StrArray.Length == 0)
				return new Rectangle(b.PointX, lineY, b.Width, lineH);
			int top = int.MaxValue, bottom = int.MinValue;
			foreach (var part in b.StrArray)
			{
				// EraFlow: 画像パーツの bottom は画像の高さ (数百 px) になるため、
				// これをボタン矩形に含めると立绘枠全体がボタンとして捕獲されてしまう。
				if (part == null || part is ConsoleDivPart || part is ConsoleImagePart) continue;
				top = Math.Min(top, part.Top);
				bottom = Math.Max(bottom, part.Bottom);
			}
			if (top == int.MaxValue) return null;
			bottom = Math.Max(top + 1, bottom);
			// EraFlow: ボタンの高さは最大 2 行まで (画面側の選択ボタン一覧で
			// 画像枠が巨大なボタンになるのを防ぐ)。
			int h = Math.Min(bottom - top, 2 * lineH);
			return new Rectangle(b.PointX, lineY + top, b.Width, h);
		}

		/// <summary>div の子行を辿る。子行の Y は DrawTo と同じく contentTop から行高ずつ。</summary>
		static void AddButtonsFromDiv(ConsoleDivPart div, int lineY, long gen,
			List<(ConsoleButtonString Button, Rectangle Rect)> result,
			HashSet<ConsoleButtonString> seen, int lineH, int clientH, Rectangle? clip, bool visibleOnly)
		{
			div.GetLayout(lineY, clientH, out var hitRect, out var divClip, out int contentTop);
			Rectangle? childClip = clip;
			if (visibleOnly)
			{
				var bound = Rectangle.Intersect(hitRect, divClip);
				if (clip is Rectangle outer) bound = Rectangle.Intersect(bound, outer);
				if (bound.IsEmpty) return;
				childClip = bound;
			}
			int y = contentTop;
			foreach (var child in div.Children)
			{
				AddButtonsFromLine(child, y, gen, result, seen, lineH, clientH, childClip, visibleOnly);
				y += lineH;
			}
		}

		/// <summary>
		/// 画面に出ているボタンを、押せる位置ごと集めて返す。
		/// 画面側はこれを使って「大きなボタン一覧」を別に描ける
		/// (era の文字は小さく、指で正確に押しづらいため)。
		/// 座標は描画バッファと同じ座標系 (左上原点)。
		/// </summary>
		public ButtonRect[] GetVisibleButtons()
		{
			if (console?.DisplayLineList == null) return [];
			long gen = console.LastButtonGeneration;
			var list = new List<ButtonRect>();
			foreach (var (b, rect) in CollectButtons(gen, visibleOnly: true))
				list.Add(new ButtonRect(
					b.ToString() ?? string.Empty,
					rect.X, rect.Y, rect.Width, rect.Height,
					b.IsInteger ? b.Input : null,
					b.IsInteger ? null : b.Inputs));
			return list.ToArray();
		}

		/// <summary>画面ボタン 1 個分。Input は整数ボタン、Inputs は文字列ボタン。</summary>
		public sealed record ButtonRect(string Text, int X, int Y, int W, int H, long? Input, string? Inputs);
		/// <summary>画面外 (スクロール範囲外) の直近 div 内ボタン。座標は持たない。</summary>
		public sealed record ButtonRectOffscreen(string Text, string? Inputs);

		/// <summary>直近ログの div 内で、現在の表示範囲外にあるボタン。</summary>
		public ButtonRectOffscreen[] GetOffscreenDivButtons()
		{
			if (console?.DisplayLineList == null) return [];
			long gen = console.LastButtonGeneration;
			var visible = new HashSet<string>(GetVisibleButtons().Select(b => b.Text));
			var result = new List<ButtonRectOffscreen>();
			foreach (var (b, _) in RecentButtons(gen))
			{
				var text = b.ToString() ?? string.Empty;
				if (!visible.Add(text)) continue;
				result.Add(new ButtonRectOffscreen(text, b.IsInteger ? b.Input.ToString() : b.Inputs));
			}
			return result.ToArray();
		}

		/// <summary>
		/// 画面ボタンを「座標ではなくオブジェクト」で直接押す。
		/// 選択ボタン一覧 (GetVisibleButtons と同じ順序) の添字を指定する。
		/// 文字色・画像・div が混在する行でも、矩形中心が文字パーツを外れて
		/// 命中しない問題が起きない。
		/// </summary>
		public EmueraTapResult ClickVisibleButtonIndex(int index)
		{
			if (console == null || index < 0)
				return EmueraTapResult.NoTarget;
			long gen = console.LastButtonGeneration;
			var buttons = CollectButtons(gen, visibleOnly: true);
			if (index >= buttons.Count)
				return EmueraTapResult.NoTarget;
			var (b, _) = buttons[index];
			return window.HandleClickButton(b);
		}

		/// <summary>
		/// 画面上のボタンを表示文字列で直接押す (座標・一覧添字に依存しない)。
		/// 数値キーパッドから "9999" などを入力したときも、ONEINPUT 制限で
		/// 先頭 1 文字に切られないようボタン object 経由で鼠入力として確定する。
		/// </summary>
		public EmueraTapResult ClickButtonByInput(string input)
		{
			if (console == null || string.IsNullOrEmpty(input))
				return EmueraTapResult.NoTarget;
			long gen = console.LastButtonGeneration;
			// CollectButtons(false) は表示行しか辿らない。abs div 内のボタンは
			// EscapedParts に入るので、そこも含めて全世代一致のボタンを探す。
			foreach (var (b, _) in RecentButtons(gen))
			{
				if (console.InputStringOf(b) != input)
					continue;
				var res = window.HandleClickButton(b);
				if (res == EmueraTapResult.Accepted)
					return res;
			}
			return EmueraTapResult.NoTarget;
		}

		/// <summary>現在世代のボタン (表示行 + 直近ログの div 内)。古いログのボタンは混入させない。</summary>
		IEnumerable<(ConsoleButtonString Button, Rectangle Rect)> RecentButtons(long gen)
		{
			var lines = console?.DisplayLineList;
			if (lines == null) yield break;
			// 直近 80 行 (外屏 ~39 行の 2 画面分) に限定。古いログの div ボタンは拾わない。
			int minLineNo = Math.Max(0, (int)console.GetLineNo - 80);
			var seen = new HashSet<ConsoleButtonString>();
			foreach (var line in lines)
				foreach (var b in line.Buttons)
					if (b != null && b.IsButton && b.Generation == gen && seen.Add(b))
						yield return (b, Rectangle.Empty);
			foreach (var part in console.RecentEscapedDivs(minLineNo))
			{
				if (part is not ConsoleDivPart div) continue;
				foreach (var line in div.Children)
					foreach (var b in line.Buttons)
						if (b != null && b.IsButton && b.Generation == gen && seen.Add(b))
							yield return (b, Rectangle.Empty);
			}
		}

		/// <summary>
		/// 文字列で一致するボタンを押す。キーワードは前から順に試す。
		/// 見つからなければ false。
		/// </summary>
		public bool ClickButtonByText(params string[] keywords)
		{
			if (console == null || keywords == null || keywords.Length == 0) return false;
			long gen = console.LastButtonGeneration;
			int lineH = Config.LineHeight > 0 ? Config.LineHeight : 24;
			var buttons = CollectButtons(gen, visibleOnly: true);
			// 上流と同じく後ろ (画面の下) から探す
			for (int i = buttons.Count - 1; i >= 0; i--)
			{
				var (b, rect) = buttons[i];
				string text = (b.ToString() ?? string.Empty).Trim();
				if (text.Length == 0) continue;
				foreach (var k in keywords)
				{
					if (string.IsNullOrEmpty(k)) continue;
					if (text.Contains(k, StringComparison.Ordinal))
					{
						var r = Click(rect.X + rect.Width / 2, rect.Y + rect.Height / 2, false);
						return r != EmueraTapResult.NoTarget;
					}
				}
			}
			return false;
		}

		/// <summary>
		/// 仮想パッド用の方向ナビゲーション。
		/// 現在のボタン一覧の中から、指定方向で一番近いものを選んで押す。
		/// 座標ベースなので、era の複数列ボタンでも自然に動く。
		/// </summary>
		public bool NavigateButton(string direction)
		{
			if (console == null) return false;
			var btns = GetVisibleButtons();
			if (btns.Length == 0) return false;

			// 直前の選択位置を覚えておく。無ければ左上から始める
			int curX = _navX, curY = _navY;
			ButtonRect? best = null;
			double bestScore = double.MaxValue;

			foreach (var b in btns)
			{
				int bx = b.X + b.W / 2, by = b.Y + b.H / 2;
				double dx = bx - curX, dy = by - curY;
				double score = direction switch
				{
					"left" => dx < 0 ? -dx + Math.Abs(dy) * 2 : double.MaxValue,
					"right" => dx > 0 ? dx + Math.Abs(dy) * 2 : double.MaxValue,
					"up" => dy < 0 ? -dy + Math.Abs(dx) * 2 : double.MaxValue,
					"down" => dy > 0 ? dy + Math.Abs(dx) * 2 : double.MaxValue,
					_ => double.MaxValue,
				};
				if (score < bestScore) { bestScore = score; best = b; }
			}
			if (best == null) return false;

			_navX = best.X + best.W / 2;
			_navY = best.Y + best.H / 2;
			var r = Click(_navX, _navY, false);
			return r != EmueraTapResult.NoTarget;
		}

		/// <summary>いま選ばれているボタンの文字 (仮想パッドのラベル用)。</summary>
		public string? CurrentNavigationLabel()
		{
			var btns = GetVisibleButtons();
			if (btns.Length == 0) return null;
			foreach (var b in btns)
			{
				int cx = b.X + b.W / 2, cy = b.Y + b.H / 2;
				if (Math.Abs(cx - _navX) <= 2 && Math.Abs(cy - _navY) <= 2)
					return (b.Text ?? string.Empty).Trim();
			}
			return null;
		}

		int _navX, _navY;

		public int SelectableButtonCount()
		{
			if (console?.DisplayLineList == null)
				return 0;
			long generation = console.LastButtonGeneration;
			return CollectButtons(generation, visibleOnly: false).Count;
		}

		/// <summary>
		/// PNG の行フィルタ。既定は None (フィルタ 0 = 無変換だけを使う)。
		///
		/// Skia の既定は「毎行 5 種のフィルタを試して一番小さいものを選ぶ」で、
		/// era の画面 (平坦な背景 + 文字) では割に合わない。
		/// TestHarness の --verify-encoders で実測した結果 (1600x1129 / erablue_resort):
		/// <code>
		/// All/6 (既定)  38.0ms  141KB      ← 現行
		/// None/3         7.5ms  115KB      ← 5 倍速くて 18% 小さい
		/// </code>
		/// フィルタと圧縮レベルは可逆なので、出力画素はどの設定でも完全に一致する。
		/// </summary>
		public static PngFilterMode PngFilter { get; set; } = PngFilterMode.Up;

		/// <summary>PNG の zlib 圧縮レベル (0〜9)。Skia の既定は 6。</summary>
		/// <remarks>
		/// EraFlow(Android): スーパーサンプリングで画布が 2 倍 (3200×1804) になると
		/// PNG エンコードが 600ms を超え、フレーム送信が詰まって操作が重くなる。
		/// Up/1 は 472ms・4.2MB (None/3 は 606ms・5.6MB) で時間もサイズも減る。
		/// 可逆なので画素は同じ。
		/// </remarks>
		public static int PngZLibLevel { get; set; } = 1;

		static SkiaSharp.SKPngEncoderFilterFlags ToSkiaFilter(PngFilterMode mode) => mode switch
		{
			PngFilterMode.NoFilters => SkiaSharp.SKPngEncoderFilterFlags.NoFilters,
			PngFilterMode.None => SkiaSharp.SKPngEncoderFilterFlags.None,
			PngFilterMode.Sub => SkiaSharp.SKPngEncoderFilterFlags.Sub,
			PngFilterMode.Up => SkiaSharp.SKPngEncoderFilterFlags.Up,
			PngFilterMode.Avg => SkiaSharp.SKPngEncoderFilterFlags.Avg,
			PngFilterMode.Paeth => SkiaSharp.SKPngEncoderFilterFlags.Paeth,
			_ => SkiaSharp.SKPngEncoderFilterFlags.AllFilters,
		};

		/// <summary>
		/// 現在の画面を PNG バイト列にして返す。WebView へ送るための暫定表示モードで使う。
		/// 描画は必要なときだけ行う (<see cref="MainWindow.EnsureRendered"/>)。
		/// </summary>
		public byte[] RenderPng() => RenderPng(PngFilter, PngZLibLevel);

		/// <summary>エンコード設定を明示する版。ベンチと検証で使う。</summary>
		public byte[] RenderPng(PngFilterMode filter, int zlibLevel)
		{
			window?.EnsureRendered();
			return window?.BackBuffer?.EncodePng(ToSkiaFilter(filter), zlibLevel);
		}

		/// <summary>backBuffer が現在の表示状態を反映していることを保証する。</summary>
		public void EnsureRendered() => window?.EnsureRendered();

		/// <summary>次の <see cref="EnsureRendered"/> で必ず描き直させる。</summary>
		public void MarkDirty() => window?.MarkDirty();

		/// <summary>
		/// 直近の描画結果の内容ハッシュ。前回と一致するなら画面は変わっていないので、
		/// PNG の再エンコードも転送も省ける。<see cref="EnsureRendered"/> の後に呼ぶこと。
		/// </summary>
		public ulong HashBackBuffer()
		{
			var bmp = window?.BackBuffer?.SkBitmap;
			return bmp == null ? 0 : FrameHash.Compute(bmp.GetPixelSpan());
		}

		/// <summary>これまでに実行したフル描画の回数。</summary>
		public long PaintCount => window?.PaintCount ?? 0;

		/// <summary>
		/// これまでにフル描画へ費やした累計時間 (ミリ秒)。
		/// 入力の前後で差分を取ると「1 回の操作で何 ms 描いていたか」が出る。
		/// </summary>
		public double PaintMs => window?.PaintMs ?? 0;

		int fixedWidth;

		/// <summary>
		/// 描画領域の高さを決める。
		///
		/// Emuera は下端から上へ行を並べるので、一番使う選択肢は必ず最下行に来る。
		/// さらに emuera.config のフォントサイズが行の高さを上回っていることがあり
		/// (例: フォント 16px / 行高 17px)、そのままだと最下行の下側が画像の外にはみ出して欠ける。
		/// 行の高さの倍数に揃えて、行が半端な位置で切れないようにする。
		/// (最下行が下にはみ出す分は MainWindow 側がビットマップに余白を持たせて受け止める)
		/// </summary>
		static int FitToLines(int height)
		{
			int lineHeight = Config.LineHeight;
			if (lineHeight <= 0)
				return Math.Max(height, 64);
			return Math.Max(height / lineHeight * lineHeight, lineHeight * 4);
		}

		/// <summary>
		/// 描画領域のサイズ変更 (画面回転など) を通知する。
		/// 幅を固定している場合は、縦横比だけ画面に合わせて高さを決める。
		/// </summary>
		public void Resize(int width, int height) => Resize(width, height, 1.0);

		/// <summary>画面側の拡大率を明示的に受け取る版。</summary>
		public void Resize(int width, int height, double scaleHint)
		{
			if (window == null || width <= 0 || height <= 0)
				return;
			if (fixedWidth > 0)
			{
				// fixedWidth は「ゲームの想定レイアウト幅」。画面側が拡大表示するときは
				// その倍率だけ実際の描画ピクセルも増やしてやらないと、CSS で引き伸ばされた
				// 文字がぼやける。width には画面側が倍率込みの値を送ってくるので、
				// それを fixedWidth で割った値を拡大率として使う。
				// width は「画面幅 × 倍率 × 2 (Retina 相当)」。基準も同じ係数で割る。
				// fixedWidth をそのまま分母にすると、等倍時でも 1.14 のような端数になり
				// 縮小→拡大を往復したときに解像度がずれる。
				// scaleHint があればそれを優先する (画面側が知っている倍率が正解)。
				// 無い場合は幅から推定するが、wrap 幅と config 幅は無関係なので
				// 推定は外れることがある。
				double zoom = scaleHint > 0
					? scaleHint
					: (fixedWidth * BasePixelRatio > 0 ? (double)width / (fixedWidth * BasePixelRatio) : 1.0);
				if (zoom < 1.0) zoom = 1.0;          // 縮小はしない (固定幅を保つ)
				if (zoom > 3.0) zoom = 3.0;          // 上げすぎるとメモリと転送が重い
				double aspect = (double)height / width;
				// 拡大は画面側の CSS 伸縮だけで行う。画布を zoom 倍にすると
				// 文字サイズ(Config.FontSize)は変わらないので、ゲームは固定幅の
				// 領域にしか描画せず右が空白になる。さらに CSS 側も zoom 倍する
				// ため 2 つの拡大が相殺され、見た目の文字は一切大きくならない
				// (= 無効な拡大)。画布は fixedWidth のままにして、CSS の伸縮で
				// 文字を本当に拡大させる。
				width = fixedWidth;
				height = (int)Math.Round(width * aspect);
				pixelRatio = 1.0;
			}
			window.SetClientSize(width, FitToLines(height));
		}


		/// <summary>
		/// 画面側が等倍時に送ってくる係数 (wrap 幅 × 2)。
		/// エンジンは config のレイアウト幅で組むが、描画ピクセルは画面密度に
		/// 合わせて 2 倍で出す必要があるため、倍率計算の基準をここに置く。
		/// </summary>
		static double BasePixelRatio => 2.0;

		/// <summary>描画ピクセル比。画面側の拡大率に対応する (1.0 で等倍)。</summary>
		public double PixelRatio => pixelRatio;
		double pixelRatio = 1.0;

		/// <summary>画面側の拡大率。1.0 で等倍。</summary>
		public double Zoom => _zoom;
		double _zoom = 1.0;

		/// <summary>
		/// 表示中のログを行ごとのテキストで返す (先頭が最古)。
		/// 画像だけでは「文字が無い」のか「描かれていない」のか分からないので、
		/// 表示崩れを調べるときの突き合わせに使う。
		/// </summary>
		public string[] GetDisplayLines()
			=> console?.GetLog(true).Split('\n').Select(s => s.TrimEnd('\r')).ToArray() ?? [];

		/// <summary>
		/// 直近の描画で使った「奥行きごとのパーツ数」。
		/// 上流の OnPaint は<b>奥行き 0 のときにだけ通常の行テキストを描く</b>ので、
		/// ここに 0 が無い画面では文字が一切出ない。表示崩れの切り分けに使う。
		/// </summary>
		public (int Depth, int Count)[] EscapedPartDepths()
			=> console?.EscapedParts?.Select(kv => (kv.Key, kv.Value.Count))
				.OrderByDescending(x => x.Key).ToArray() ?? [];

		/// <summary>直近の描画で使ったパーツの位置。表示崩れの調査用。</summary>
		public (int Depth, string Kind, int Top, int Bottom, int Line)[] EscapedPartBoxes()
			=> console?.EscapedParts?
				.SelectMany(kv => kv.Value.Select(p => (
					Depth: kv.Key,
					Kind: p.GetType().Name,
					p.Top,
					p.Bottom,
					Line: p.Parent?.ParentLine?.LineNo ?? -1)))
				.OrderByDescending(x => x.Depth).ThenBy(x => x.Line).ToArray() ?? [];

		/// <summary>描画領域の高さ。上流の絶対配置 div はこの値を基準に置かれる。</summary>
		public int CanvasHeight => window?.MainPicBox?.Height ?? 0;

		/// <summary>現在の画面を PNG に書き出す (移植の目視確認用)。</summary>
		public void SaveScreenshot(string path)
		{
			window?.EnsureRendered();
			window?.BackBuffer?.Save(path, System.Drawing.ImageFormat.Png);
		}


		// ===== 不启动引擎也能用的配置读写 =====

		/// <summary>
		/// 起動せずに emuera.config を読み書きするための軽量エントリ。
		/// Program.Initialize だけで ConfigData が使えるので、描画もスレッドも作らない。
		/// 戻り値は同じ ConfigEntry だが、こちらは設定画面専用 (ゲーム起動なし)。
		/// </summary>
		public static IReadOnlyList<ConfigEntry> ReadConfigFile(string gameDir)
		{
			Program.Initialize(gameDir);
			ConfigData.Instance.LoadConfig();
			Config.SetConfig(ConfigData.Instance);
			return CollectConfigEntries();
		}

		/// <summary>設定を 1 件書き換えて保存する (エンジン起動なし)。</summary>
		public static bool WriteConfigFile(string gameDir, string key, string value)
		{
			Program.Initialize(gameDir);
			ConfigData.Instance.LoadConfig();
			Config.SetConfig(ConfigData.Instance);
			return ApplyConfigEntry(key, value);
		}

		/// <summary>
		/// 選べるフォント名の一覧。ゲームの font/ と共通フォント置き場を
		/// 両方走査し、ファミリ名で返す (emuera.config にはこの名前を書く)。
		/// </summary>
		public static IReadOnlyList<string> GetAvailableFonts(string gameDir)
		{
			var set = new List<string>();
			try { Program.Initialize(gameDir); } catch { return Array.Empty<string>(); }

			foreach (var dir in new[] { Program.FontDir, Program.SharedFontDir })
			{
				if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
				foreach (var path in Directory.EnumerateFiles(dir, "*", new EnumerationOptions
				{
					RecurseSubdirectories = true, IgnoreInaccessible = true,
				}))
				{
					var ext = Path.GetExtension(path);
					if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
						&& !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase)
						&& !ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
						continue;
					try
					{
						// 端末に入っているフォント名を直接読む
						using var tf = SkiaSharp.SKTypeface.FromFile(path);
						if (tf != null && !string.IsNullOrEmpty(tf.FamilyName) && !set.Contains(tf.FamilyName))
							set.Add(tf.FamilyName);
					}
					catch { }
				}
			}
			set.Sort(StringComparer.OrdinalIgnoreCase);
			return set;
		}

		static IReadOnlyList<ConfigEntry> CollectConfigEntries()
		{
			var list = new List<ConfigEntry>();
			foreach (var pair in ConfigData.Instance.GetConfigNameDic())
			{
				AConfigItem? item;
				try { item = ConfigData.Instance.GetConfigItem(pair.Key); } catch { continue; }
				if (item == null) continue;
				string value;
				try { value = item.ValueToString(); } catch { continue; }
				string kind;
				IReadOnlyList<string>? options = null;
				if (item is ConfigItem<bool>) kind = "bool";
				else if (item is ConfigItem<int> or ConfigItem<long>) kind = "number";
				else if (item is ConfigItem<Color>) kind = "color";
				else if (IsEnumItem(item))
				{
					kind = "enum";
					options = EnumValuesOf(item);
				}
				else kind = "text";
				string text = pair.Value ?? item.Text ?? pair.Key.ToString();
				int cut = text.IndexOf('/');
				if (cut > 0) text = text.Substring(0, cut);
				list.Add(new ConfigEntry(pair.Key.ToString(), text, value, kind, options));
			}
			return list;
		}

		// 設定項目が列挙型かどうか。上流の ConfigItem は
		// ConfigItem<T> で T が列挙のときだけ選択肢を持つ
		static bool IsEnumItem(AConfigItem item)
		{
			foreach (var t in EnumItemTypes)
				if (t.IsInstanceOfType(item)) return true;
			return false;
		}

		static readonly Type[] EnumItemTypes =
		[
			typeof(ConfigItem<TextDrawingMode>),
			typeof(ConfigItem<DisplayWarningFlag>),
			typeof(ConfigItem<ReduceArgumentOnLoadFlag>),
			typeof(ConfigItem<UseLanguage>),
			typeof(ConfigItem<TextEditorType>),
		];

		static readonly Dictionary<Type, Type> EnumUnderlying = EnumItemTypes.ToDictionary(
			t => t, t => t.GetGenericArguments()[0]);

		/// <summary>列挙型の選択肢を文字列で返す。TryParse は大文字小文字を無視する。</summary>
		static IReadOnlyList<string> EnumValuesOf(AConfigItem item)
		{
			foreach (var pair in EnumUnderlying)
			{
				if (!pair.Key.IsInstanceOfType(item)) continue;
				var names = Enum.GetNames(pair.Value);
				// 数値として有効な順に並べる (GRAPHICS=0, TEXTRENDERER=1, ...)
				return names.OrderBy(n => (int)Enum.Parse(pair.Value, n)).ToArray();
			}
			return Array.Empty<string>();
		}

		static bool ApplyConfigEntry(string key, string value)
		{
			if (string.IsNullOrEmpty(key)) return false;
			AConfigItem? item;
			try { item = ConfigData.Instance.GetConfigItem(key); } catch { return false; }
			if (item == null) return false;
			// TryParse は bool / Color / char / int / long / 列挙 / string を
			// すべて自前で振り分けてくれる。ここで型ごとに分岐すると
			// 列挙 (TextDrawingMode など) を取りこぼすので、必ずこれを使う。
			try
			{
				if (!item.TryParse(value))
					return false;
			}
			catch { return false; }
			try { return ConfigData.Instance.SaveConfig(); } catch { return false; }
		}

		// ===== 游戏配置 (emuera.config) 的读写 =====

		/// <summary>設定 1 件分のスナップショット。画面側へはこの形で渡す。</summary>
		/// <summary>
		/// 設定 1 件分のスナップショット。
		/// Kind: "bool" | "number" | "enum" | "color" | "text"
		/// Options: Kind が "enum" のときの選択肢 (ない場合は空)。
		/// </summary>
		public sealed record ConfigEntry(
			string Key, string Text, string Value, string Kind,
			IReadOnlyList<string>? Options = null);

		/// <summary>
		/// 編集可能な設定項目の一覧を返す。
		/// Kind は値の種類で、画面側がどの入力 UI を出すかを決めるのに使う:
		/// "bool" は真偽値、"number" は整数、"text" はその他。
		/// </summary>
		public IReadOnlyList<ConfigEntry> GetConfigEntries()
		{
			var list = new List<ConfigEntry>();
			foreach (var pair in ConfigData.Instance.GetConfigNameDic())
			{
				AConfigItem? item;
				try { item = ConfigData.Instance.GetConfigItem(pair.Key); }
				catch { continue; }
				if (item == null) continue;
				string value;
				try { value = item.ValueToString(); } catch { continue; }
				string kind = item is ConfigItem<bool> ? "bool"
					: item is ConfigItem<int> or ConfigItem<long> ? "number"
					: "text";
				// 名前にスラッシュ区切りで和英が入っているので、日本語側だけ使う
				string text = pair.Value ?? item.Text ?? pair.Key.ToString();
				int cut = text.IndexOf('/');
				if (cut > 0) text = text.Substring(0, cut);
				list.Add(new ConfigEntry(pair.Key.ToString(), text, value, kind));
			}
			return list;
		}

		/// <summary>
		/// 設定を 1 件書き換えて emuera.config へ保存する。
		/// 呼び出し側で「再起動が必要」な旨を利用者へ伝えること。
		/// </summary>
		public bool SetConfigEntry(string key, string value)
		{
			if (string.IsNullOrEmpty(key)) return false;
			AConfigItem? item;
			try { item = ConfigData.Instance.GetConfigItem(key); }
			catch { return false; }
			if (item == null) return false;
			try
			{
				if (item is ConfigItem<bool> b)
					b.Value = value is "1" or "true" or "True" or "YES" or "Yes" or "はい";
				else if (item is ConfigItem<int> i && int.TryParse(value, out int iv))
					i.Value = iv;
				else if (item is ConfigItem<long> l && long.TryParse(value, out long lv))
					l.Value = lv;
				else
					item.SetValue(value);
			}
			catch { return false; }
			try { return ConfigData.Instance.SaveConfig(); }
			catch { return false; }
		}

		public void Dispose()
		{
			console?.Dispose();
			window?.Dispose();
		}
	}
}
