//新設したコンフィグ設定のロード、セーブ、公開を担当する。
using System.IO;
using System.Text.Json;


namespace MinorShift.Emuera.Runtime.Config.JSON;
static class JSONConfig
{
	public static JSONConfigData Data;

	const string _configFileName = "setting.json";

	// 毎回 Program.ExeDir から引き直す。
	// static フィールドの初期化子にすると「最初に触ったときのゲームフォルダ」で
	// 固定されてしまい、同じプロセスで別のゲームを開くと setting.json を
	// 取り違える (UseScopedVariableInstruction が false 扱いになり、
	// VARI/VARS を使うゲームが「識別子が解釈できない」で起動不能になる)。
	static string ConfigFilePath => Program.ExeDir + _configFileName;

	public static void Load()
	{
		string _configFilePath = ConfigFilePath;
		if (!File.Exists(_configFilePath))
		{
			var defaultData = new JSONConfigData();
			var defaultJson = JsonSerializer.Serialize(defaultData);
			File.WriteAllText(_configFilePath, defaultJson);
		}

		var json = File.ReadAllText(_configFilePath);

		Data = JsonSerializer.Deserialize<JSONConfigData>(json);
	}

	public static void Save()
	{
		var json = JsonSerializer.Serialize(Data);
		File.WriteAllText(ConfigFilePath, json);
	}
}
