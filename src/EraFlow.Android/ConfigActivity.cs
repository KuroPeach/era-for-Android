using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Webkit;
using MinorShift.Emuera.Api;
using System.Text.Json;

namespace EraFlow;

/// <summary>
/// 游戏配置编辑。从游戏库长按菜单进入，不启动游戏本体。
/// 配置项由引擎枚举，中文名只是界面文案，写回一律用原始 key。
/// </summary>
[Activity(Label="游戏配置",Exported=false,Theme="@style/EraTheme",ScreenOrientation=ScreenOrientation.SensorPortrait,ConfigurationChanges=ConfigChanges.ScreenSize|ConfigChanges.Orientation|ConfigChanges.KeyboardHidden)]
public sealed class ConfigActivity:Activity
{
 WebView web=null!;string gamePath="",gameTitle="";

 protected override void OnCreate(Bundle? state)
 {
  base.OnCreate(state);
  gamePath=Intent?.GetStringExtra("path")??"";
  gameTitle=Intent?.GetStringExtra("title")??"";
  web=new WebView(this);Platform.Configure(this,web,false);
  web.AddJavascriptInterface(new JsBridge(Receive),"Android");
  web.SetWebViewClient(new LocalClient(()=>{ },u=>u.StartsWith("file:///android_asset/")));
  Platform.SetContent(this,web);web.LoadUrl("file:///android_asset/config.html");
 }

 void SendConfigs()
 {
  try
  {
   var items=EmueraEngine.ReadConfigFile(gamePath)
    .Select(e=>new{k=e.Key,text=e.Text,v=e.Value,kind=e.Kind,opts=e.Options}).ToArray();
   // 字體可選項：遊戲 font/ 與共用字體池兩處都掃
   string[] fonts;
   try { fonts=EmueraEngine.GetAvailableFonts(gamePath).ToArray(); }
   catch { fonts=Array.Empty<string>(); }
   Platform.Send(this,web,"configs",new{title=gameTitle,items,fonts,error=(string?)null});
  }
  catch(Exception e)
  {
   Android.Util.Log.Error("EraFlowConfig",e.ToString());
   Platform.Send(this,web,"configs",new{title=gameTitle,items=Array.Empty<object>(),error="读取配置失败："+e.Message});
  }
 }

 void Receive(string json)=>RunOnUiThread(()=>{
  try{using var doc=JsonDocument.Parse(json);var d=doc.RootElement;
   switch(d.GetProperty("action").GetString())
   {
    // 页面脚本定义完 window.Era 后才发这个，此时再推数据不会丢
    case "ready":SendConfigs();break;
    case "back":Finish();break;
    case "save":
     var key=d.GetProperty("k").GetString()??"";
     var val=d.GetProperty("v").GetString()??"";
     if(key.Length>0){
      bool ok=EmueraEngine.WriteConfigFile(gamePath,key,val);
      Platform.Send(this,web,"saved",new{ok,k=key});
     }
     SendConfigs();
     break;
   }}catch(Exception e){Android.Util.Log.Warn("EraFlowConfig",e.Message);}});
}
