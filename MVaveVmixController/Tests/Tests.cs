using System.Windows;
using System.Windows.Threading;
using System.Net.Http;
using System.IO;
using System.Text;
namespace MVaveVmixController;
class Tests{
 [STAThread] public static int Main(string[] args){
    var app=new App();app.InitializeComponent();
    var w=new MainWindow(true);int exit=1;
    w.Dispatcher.InvokeAsync(async ()=>{
        try{if(args.Contains("--pocket")) await w.Hardware(); else await w.Test(args);exit=0;}catch(Exception ex){Console.WriteLine(ex);}
        finally{Dispatcher.ExitAllFrames();}
    });
    Dispatcher.Run();return exit;
 }
}
class Mock:HttpMessageHandler{
 public string Xml="";
 public List<string> Calls=[];
 public TaskCompletionSource<HttpResponseMessage>? Delay;
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token){
    Calls.Add(Uri.UnescapeDataString(req.RequestUri!.ToString()));
    return Delay?.Task??Task.FromResult(new HttpResponseMessage(){Content=new StringContent(Xml)});
 }
}
public partial class MainWindow{
 internal async Task Hardware(){
    RefreshMidiDevices();
    Check(MidiInCombo.Text=="SMC-PAD Pocket" && MidiOutCombo.Text=="SMC-PAD Pocket","primary ports");
    ListenOnly.IsChecked=true;
    try{
        ConnectButton_Click(this,new());
        for(int i=0;i<100 && !Sync.IsEnabled;i++)await Task.Delay(100);
        Console.WriteLine(BackupLabel.Text+" "+RgbStatus.Text);
        Check(initial?.Length==11724 && Sync.IsChecked!=true,"live backup without color writes");
        await Task.Delay(2400);
        Check(Sync.IsEnabled,"heartbeat");
    }finally{StopMidi();}
 }
 static void Check(bool ok,string name){
    if(!ok)throw new Exception(name);
    Console.WriteLine("PASS "+name);
 }
 static IEnumerable<byte[]> Frames(string path){
    var b=File.ReadAllBytes(path);
    var messages=new Dictionary<byte,List<byte>>{{4,new()},{132,new()}};
    for(int i=0;i<b.Length;){
        int pos=i+28;
        int type=BitConverter.ToInt32(b,i);
        int size=BitConverter.ToInt32(b,i+4);
        if(size<12||size>b.Length-i)throw new InvalidDataException();
        i+=size;
        if(type!=6||BitConverter.ToUInt16(b,pos+19)!=1||!messages.TryGetValue(b[pos+21],out var bytes))continue;
        int end=pos+BitConverter.ToInt32(b,pos-8);
        for(int j=pos+BitConverter.ToUInt16(b,pos);j+4<=end;j+=4){
            int c=b[j]&15;
            if(c<4||c>7)continue;
            bytes.AddRange(b[(j+1)..(j+1+(c==4?3:c-4))]);
            if(c!=4){yield return bytes.ToArray();bytes.Clear();}
        }
    }
 }
 internal async Task Test(string[] args){
    var frames=Directory.GetFiles(args[0],"*.pcapng").OrderBy(x=>x.Length).Reverse().SelectMany(Frames).ToList();
    Check(frames.Count==226&&frames.All(f=>{
        var raw=Pocket.Decode(f);return Pocket.Encode(raw[2],raw[6..^1]).SequenceEqual(f);
    }),"226 exact SysEx round trips");
    var pairs=frames.Chunk(2).ToList();
    int writes=0;
    pocket=new Pocket(msg=>{
        var pair=pairs.First(p=>p[0].SequenceEqual(msg));
        pocket!.Receive(pair[1][..5]);pocket.Receive(pair[1][5..]);
    });
    initial=await pocket.Read();
    Check(initial.Length==11724,"model + 12 captured blocks");
    await pocket.Write(48,0xff0000);await pocket.Write(49,0xff0000);
    Check(true,"exact write frames and ACK");
    var corrupted=frames[0].ToArray();corrupted[5]^=1;
    try{Pocket.Decode(corrupted);throw new Exception("checksum");}catch(InvalidDataException){}
    pocket=new Pocket(_=>pocket!.Receive(Pocket.Encode(0,1)));
    try{await pocket.Write(48,1);throw new Exception("ACK");}catch(IOException){}
    Check(true,"reject checksum and negative ACK");
    var fake=new Mock();_http.Dispose();_http=new HttpClient(fake);
    var p=Pads.Single(p=>p.Note==48);
    p.InputKey="X";Choice("X","Test");
    PadsGrid.Measure(new Size(1400,900));PadsGrid.Arrange(new Rect(0,0,1400,900));PadsGrid.UpdateLayout();
    async Task Feed(string input){
        fake.Xml="<vmix><inputs>"+input+"</inputs></vmix>";await Poll();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    await Feed("<input key='X' volume='6.25' muted='True'/>");
    Check(p.StateText=="Mute"&&p.CurrentVolume==50,"mute and level");
    await Feed("");Check(p.InputKey=="X"&&p.StateText=="Нет входа","missing assignment retained");
    await Feed("<input key='X' volume='0'/>");
    Check(p.StateText=="Выключен","reconnect");
    fake.Delay=new();
    Request(p,null);Request(p,null);
    var slow=fake.Delay;fake.Delay=null;slow.SetResult(new());
    for(int attempt=0;attempt<200 && targets.Values.Any(t=>t.Busy);attempt++)await Task.Delay(10);
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(fake.Calls[^2].EndsWith("100,700")&&fake.Calls[^1].EndsWith("0,700"),"serialized double tap");
    await Poll();
    fake.Delay=new();int before=fake.Calls.Count;
    var active=Poll();await Poll();Check(fake.Calls.Count==before+1,"single flight");
    slow=fake.Delay;fake.Delay=null;slow.SetResult(new(){Content=new StringContent("<html/>")});await active;
    before=fake.Calls.Count;Request(p,true);
    Check(!Online&&fake.Calls.Count==before&&p.InputKey=="X","invalid XML blocks commands");
    fake.Xml="<html/>"; lastPollError=null; await Poll();
    await Feed("<input key='X' volume='0'/>");
    Check(BottomStatus.Text=="Связь с vMix восстановлена","clear stale API error");
    _settingsPath=Path.Combine(args[1],"pads.json");
    VmixUrlBox.Text="http://localhost:8090/api/";SaveSettingsButton_Click(this,new());
    p.InputKey="";api="";LoadSettings();Check(p.InputKey=="X"&&api==VmixUrlBox.Text&&api.Contains("8090"),"settings");
    nextPing=long.MaxValue;foreach(var pad in Pads)colors[pad.Note]=Original(pad.Note);
    pocket=new Pocket(msg=>{
        var raw=Pocket.Decode(msg);
        if(raw[2]!=34||BitConverter.ToInt32(raw,7)!=1149)throw new Exception("wrong RGB offset");
        writes++;pocket!.Receive(Pocket.Encode(0,0));
    });
    await Feed("<input key='X' volume='100'/>");
    Sync.IsEnabled=true;Sync.IsChecked=true;
    await Task.Delay(180);Render();
    Check(writes==1&&colors[48]==0xff00,"green and dedup");
    Restore(this,new());await Task.Delay(180);
    Check(writes==2&&colors[48]==Original(48),"restore");
        Sync.IsChecked=false;
    await Feed("<input key='X' volume='0'/>");
    Request(p,true);targets["X"].Deadline=0;Render();
    Check(p.StateText=="Выключен","transition timeout");
    foreach(var note in Enumerable.Range(36,16)){
        var rgb=Pocket.Encode(34,[5,..BitConverter.GetBytes(Pocket.Offset(note)),3,0,0,255,255,255]);
        if(initial[Pocket.Offset(note)-3]!=note||Pocket.Decode(rgb)[16]!=255)throw new Exception("note map");
    }
    Check(true,"16 RGB offsets");
    pocket=new Pocket(msg=>{});
    try{await pocket.Heartbeat();throw new Exception("missing timeout");}catch(TimeoutException){}
    Check(true,"silent device timeout");
        await Poll();before=fake.Calls.Count;
    foreach(int msg in new[]{0x7f3090,0x7f3099,0x7f3099,0x003099,0x7f3099,0x003089})
        Notes(null,new NAudio.Midi.MidiInMessageEventArgs(msg,0));
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(fake.Calls.Count==before+2&&_heldNotes.Count==0,"channel filter, repeated NoteOn and both releases");
    ListenOnly.IsChecked=true;
    before=fake.Calls.Count;
    Notes(null,new NAudio.Midi.MidiInMessageEventArgs(0x7f3099,0));
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(fake.Calls.Count==before,"listen only suppresses commands");
    ConnectButton_Click(this,new());Check(_midiIn==null&&MidiStatus.Text.Contains("Выберите"),"empty MIDI");
    var root=(FrameworkElement)Content;
    MidiInCombo.Items.Add(new MidiDeviceItem{Name="SMC-PAD Pocket_004 (Windows MIDI)"});
    MidiInCombo.SelectedIndex=0;
    MidiOutCombo.Items.Add(new MidiDeviceItem{Name="SMC-PAD Pocket_004"});
    MidiOutCombo.SelectedIndex=0;
    Pads[0].InputKey="X";Pads[1].InputKey="Y";Pads[2].InputKey="Z";
    Choice("Y","Ведущий");Choice("Z","Репортер");
    await Feed("<input key='X' title='Звуковая дорожка трансляции из зала спортивного комплекса' number='12' volume='50'/><input key='Y' number='8' title='Ведущий' volume='0'/><input key='Z' number='4' title='Репортёр' volume='30' muted='True'/>");
    MidiStatus.Text="MIDI IN + OUT";RgbStatus.Text="RGB активен";BottomStatus.Text="Настройки сохранены";
    foreach(var (w,h) in new[]{(884,520),(1184,840),(1500,960)})
    for(int i=0;i<Tabs.Items.Count;i++){ fresh=Environment.TickCount64; Render();
        Tabs.SelectedIndex=i;
        root.Measure(new Size(w,h));root.Arrange(new Rect(0,0,w,h));root.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        root.UpdateLayout();
                void Verify(DependencyObject node){
            if(node is System.Windows.Controls.Button btn && btn.IsVisible && btn.Content is string title && btn.ActualWidth<=0)
                throw new Exception("Hidden button "+title);
            if(node is System.Windows.Controls.ContentPresenter cp && cp.Content is string label && cp.TemplatedParent is System.Windows.Controls.Button button){
                if(cp.ActualWidth>button.ActualWidth || cp.ActualHeight>button.ActualHeight)
                    throw new Exception("Button overflow "+label);
            }
            for(int j=0;j<System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);j++)
                Verify(System.Windows.Media.VisualTreeHelper.GetChild(node,j));
        }
        Verify(root);
        var bmp=new System.Windows.Media.Imaging.RenderTargetBitmap(w,h,96,96,System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(root);
        var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var file=File.Create(Path.Combine(args[1],$"tab-{w}-{i}.png"));encoder.Save(file);
    }
    Check(Tabs.Items.Count==5,"5 tabs x 3 sizes, button bounds");Console.WriteLine("Screens "+args[1]);
 }
}








