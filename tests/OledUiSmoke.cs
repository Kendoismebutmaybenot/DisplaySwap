// Run through run-ui-smoke.ps1. Builds no fake controls: this enters the shipped WPF app
// with only its existing synthetic hardware backend and a scratch portable profile store.
using DisplaySwap;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SD = System.Drawing;
using WF = System.Windows.Forms;

static class OledUiSmoke
{
    static string output;
    static readonly string[][] Presets = {
        new[]{"Black (default)","#000000"}, new[]{"Slate","#111318"}, new[]{"Charcoal","#1A1A1A"},
        new[]{"Navy","#0D1424"}, new[]{"Purple","#160F22"}, new[]{"Green","#0C1A14"}, new[]{"Red","#1E0E10"}
    };
    static int passed, result = 1;
    static void Check(bool yes, string label) { if (!yes) throw new Exception(label); Console.WriteLine("PASS " + label); passed++; }
    static DisplaySetting Panel(string name, string path, int w, int h, int x, int y, int hz, bool hdr, string mode)
    {
        return new DisplaySetting { Name=name, DevicePath=path, Width=w, Height=h, X=x, Y=y, Hz=hz, RefreshHz=hz,
            HdrSupported=hdr, Hdr=mode, Rates=Demo.Rates(w) };
    }
    static Profile Profile(string name, string hotkey, string audio, string id, params DisplaySetting[] displays)
    {
        return new Profile { Name=name, Hotkey=hotkey, AudioName=audio, AudioId=id, Displays=displays.ToList() };
    }
    static Store Sample()
    {
        var st = new Store();
        Func<DisplaySetting> desk = () => Panel("Desk Monitor",Demo.DeskPath,2560,1440,0,0,240,true,"on");
        Func<DisplaySetting> side = () => Panel("Side Monitor",Demo.SidePath,1920,1080,2560,180,144,false,"keep");
        Func<DisplaySetting> tv = () => Panel("Living Room TV",Demo.TvPath,3840,2160,0,0,120,true,"on");
        var pair = tv(); pair.X=2560; pair.Y=0;
        var joinedDesk=desk();
        joinedDesk.Profile="Desk Monitor HDR.icc";
        pair.Profile="Living Room TV HDR.icc";
        var tvOnly=tv(); tvOnly.Profile=pair.Profile;
        st.Profiles.Add(Profile("Desk","Ctrl+Alt+1","Headphones (USB Audio)","{demo}.{1}",desk(),side()));
        st.Profiles.Add(Profile("Living room","Ctrl+Alt+2","Living Room TV (NVIDIA High Definition Audio)","{demo}.{4}",tvOnly));
        st.Profiles.Add(Profile("Desk + TV","",null,null,joinedDesk,pair));
        st.Profiles.Add(Profile("Streaming","Ctrl+Alt+3","Speakers (Realtek(R) Audio)","{demo}.{2}",Panel("Desk Monitor",Demo.DeskPath,2560,1440,0,0,144,true,"keep")));
        return st;
    }
    static T Find<T>(Window win, string name) where T : class { return (T)win.FindName(name); }
    static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        yield return root;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach(var child in Tree(VisualTreeHelper.GetChild(root,i))) yield return child;
    }
    static Button Rail(Window win,string id,string name)
    {
        return Tree(Find<StackPanel>(win,"ProfileList")).OfType<Button>()
            .Single(b => AutomationProperties.GetAutomationId(b)==id && ((Profile)b.Tag).Name==name);
    }
    static void Click(Button button) { if(!button.IsEnabled) throw new Exception("Disabled button: "+button.Name);button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,button)); }
    static void Layout(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));
        win.UpdateLayout();
    }
    static void Snap(FrameworkElement root, string name)
    {
        if(String.IsNullOrEmpty(output)) return;
        int w=(int)Math.Ceiling(root.ActualWidth),h=(int)Math.Ceiling(root.ActualHeight);
        if(w<1||h<1) throw new Exception("No drawable bounds for "+name);
        var image=new RenderTargetBitmap(w*2,h*2,192,192,PixelFormats.Pbgra32);
        image.Render(root);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using(var f=File.Create(Path.Combine(output,name+".png"))) encoder.Save(f);
    }
    static void InspectTray()
    {
        var ui=new MainUi(Sample(),true);
        var field=typeof(MainUi).GetField("trayIcon",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
        var icon=(WF.NotifyIcon)field.GetValue(ui);
        {
            var menu=icon.ContextMenuStrip;
            var active=menu.Items.OfType<WF.ToolStripMenuItem>().Where(m=>m.Checked).Single();
            Check(active.Text=="Desk" && icon.Icon!=null,"the tray keeps its active profile marker and app icon");
            if(!String.IsNullOrEmpty(output))
            {
                var bg=Theme.Shade("20242C"); menu.BackColor=SD.Color.FromArgb(bg.R,bg.G,bg.B);
                menu.CreateControl(); menu.PerformLayout();
                using(var image=new SD.Bitmap(menu.Width,menu.Height))
                {
                    menu.DrawToBitmap(image,new SD.Rectangle(0,0,menu.Width,menu.Height));
                    image.Save(Path.Combine(output,"07-Tray.png"),SD.Imaging.ImageFormat.Png);
                }
            }
        }
    }
    static Rect Bounds(FrameworkElement e,Visual relative)
    {
        var r=e.TransformToAncestor(relative).TransformBounds(new Rect(0,0,e.ActualWidth,e.ActualHeight));
        return r;
    }
    static void PickSwatch(Border swatch)
    {
        var args = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            { RoutedEvent=UIElement.MouseLeftButtonUpEvent };
        swatch.RaiseEvent(args);
    }
    static void EditCustomColour(Window owner, Border swatch, string hex, bool save)
    {
        Exception failure=null;
        owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(() => {
            var picker=owner.OwnedWindows.Cast<Window>().SingleOrDefault(w=>w.IsVisible);
            try
            {
                if(picker==null)throw new Exception("Custom colour dialog did not open.");
                var entry=Tree(picker).OfType<TextBox>().Single();
                entry.Focus();
                System.Windows.Input.Keyboard.Focus(entry);
                if(!entry.IsKeyboardFocused)throw new Exception("Custom colour text box did not receive keyboard focus.");
                entry.Text=hex;
                if(((SolidColorBrush)owner.Background).Color!=(Color)ColorConverter.ConvertFromString(hex))
                    throw new Exception("The colour picker did not preview the entered colour.");
                Click(Tree(picker).OfType<Button>().Single(b=>Equals(b.Content, save?"Save":"Cancel")));
            }
            catch(Exception ex)
            {
                failure=ex;
                if(picker!=null)picker.Close();
            }
        }));
        PickSwatch(swatch);
        if(failure!=null) throw failure;
    }
    static void CheckColour(Window window,string hex, string label)
    {
        var expected=(Color)ColorConverter.ConvertFromString(hex);
        var frame=window.Content as Grid;
        var clip=Find<Canvas>(window,"Preview");
        var panes=clip.Children.OfType<Border>().ToArray();
        var persisted=Store.Load().Settings.Background ?? "#000000";
        Check(window.Background is SolidColorBrush && ((SolidColorBrush)window.Background).Color==expected &&
              frame!=null && frame.Background is SolidColorBrush && ((SolidColorBrush)frame.Background).Color==expected &&
              Find<Border>(window,"MainPanel").Background==null &&
              persisted==hex && panes.Length>0 && panes.All(b=>b.Background is SolidColorBrush &&
              ((SolidColorBrush)b.Background).Color==Colors.Black && ((SolidColorBrush)b.BorderBrush).Color!=Colors.Black), label);
    }
    static void SaveRestartFixture(string hex)
    {
        var path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"restarts",hex.TrimStart('#')+".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.Copy(Store.FilePath,path,true);
    }
    static Window ShowOffscreen(Application app)
    {
        var win=app.Windows.Cast<Window>().Single();
        win.ShowActivated=false;
        win.ShowInTaskbar=false;
        win.WindowStartupLocation=WindowStartupLocation.Manual;
        win.Left=-20000; win.Top=-20000;
        win.Show(); Layout(win);
        return win;
    }
    static void Inspected()
    {
        var app=Application.Current;
        try
        {
            var win=ShowOffscreen(app);
            var root=(FrameworkElement)win.Content;
            Check(Find<TextBlock>(win,"ProfileCount").Text=="04","four saved demo profiles shown");
            Check(Find<TextBlock>(win,"DetailActive").Visibility==Visibility.Visible,"matching desk setup marked active");
            var liveBefore=Find<TextBlock>(win,"CurrentText").Text;
            Check(liveBefore.Contains("Desk Monitor") && liveBefore.Contains("240"),"live summary uses synthetic backend values");
            Snap(root,"01-Desk");
            Check(Find<Image>(win,"BrandMark").Source is DrawingImage && win.Icon!=null,"the built app displays the native two-screen mark and window icon");
            CheckColour(win,"#000000","default chassis and screen glass are solid black, with separate bezels");
            Click(Rail(win,"SelectProfile","Living room"));Layout(win);
            Check(Find<TextBox>(win,"NameBox").Text=="Living room","select changes editor");
            Check(Find<TextBlock>(win,"DetailActive").Visibility==Visibility.Collapsed,"browsing an inactive profile does not mark it active");
            Check(AutomationProperties.GetName(Rail(win,"SelectProfile","Desk")).Contains("active"),"actual active row stays identified");
            Check(Find<TextBlock>(win,"CurrentText").Text==liveBefore,"browsing does not change live readout");
            var sub=Find<TextBlock>(win,"DetailSub").Text;
            Check(sub.Contains("4K") && sub.Contains("120 Hz") && sub.Contains("HDR") && sub.Contains("Living Room TV"),"4K profile summary uses stored resolution, rate, HDR and device");
            Check(Find<CheckBox>(win,"ChannelToggle").IsChecked==false && Find<CheckBox>(win,"SpatialToggle").IsChecked==false,"optional audio overrides stay off for existing profiles");
            Check(Find<ComboBox>(win,"ChannelBox").Visibility==Visibility.Collapsed && Find<ComboBox>(win,"SpatialBox").Visibility==Visibility.Collapsed,"disabled overrides are not represented as Windows settings");
            Check(Rail(win,"SelectProfile","Living room").Focusable && Rail(win,"SwitchProfile","Living room").Focusable,"selection and quick switch are separate keyboard targets");
            Snap(root,"02-Living-room");
            Click(Rail(win,"SelectProfile","Desk + TV")); Layout(win);
            Snap(root,"06-Desk-and-TV");
            Click(Rail(win,"SelectProfile","Living room")); Layout(win);
            Click(Find<Button>(win,"ApplyBtn"));Check(Find<TextBlock>(win,"StatusText").Text.Contains("Living room"),"primary action reaches existing demo apply");
            Click(Rail(win,"SwitchProfile","Desk"));Check(Find<TextBlock>(win,"StatusText").Text.Contains("Desk"),"one-click rail switch still applies its own target");
            Click(Rail(win,"SelectProfile","Streaming"));Layout(win);
            Check(!Find<TextBlock>(win,"DetailSub").Text.Contains("HDR"),"leave-HDR-alone profile is not advertised as on or off");
            var toggle=Find<CheckBox>(win,"ChannelToggle");toggle.IsChecked=true;toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,toggle));
            var spatial=Find<CheckBox>(win,"SpatialToggle");spatial.IsChecked=true;spatial.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,spatial));
            Layout(win);
            Check(Find<ComboBox>(win,"ChannelBox").Visibility==Visibility.Visible && Find<ComboBox>(win,"FullRangeBox").IsVisible && Find<ComboBox>(win,"SpatialBox").IsVisible,"optional channels, full-range and spatial selectors remain reachable");
            var sound=Find<Grid>(win,"SoundGrid");
            foreach(double width in new[]{1140.0,1060.0,962.0,860.0})
            {
                win.Width=width;win.Height=width==860?640:808;Layout(win);
                var selectors=new FrameworkElement[]{Find<StackPanel>(win,"ChannelsPanel"),Find<CheckBox>(win,"SpatialToggle"),Find<ComboBox>(win,"SpatialBox"),Find<ComboBox>(win,"SoundBox")};
                bool good=true;
                for(int i=0;i<selectors.Length;i++)
                {
                    var r=Bounds(selectors[i],sound);
                    if(r.Left < -1 || r.Right>sound.ActualWidth+1 || r.Width<15) good=false;
                    for(int j=0;j<i;j++){var intersect=Rect.Intersect(r,Bounds(selectors[j],sound));if(!intersect.IsEmpty && intersect.Width>1&&intersect.Height>1) good=false;}
                }
                Check(good,"sound controls neither overlap nor extend outside the editor at "+width+" DIP");
                if(width==860)Snap(root,"03-Compact");
            }
            win.Width=1140;win.Height=808;Layout(win);
            var sv=Tree(Find<FrameworkElement>(win,"Detail")).OfType<ScrollViewer>().First(v=>v.Content is StackPanel);
            sv.ScrollToEnd();Layout(win);Snap(root,"04-Sound");
            Click(Find<Button>(win,"SettingsBtn")); Layout(win);
            var popup=Find<Popup>(win,"SettingsPopup");Check(popup.IsOpen,"existing settings popup opens");
            Check(Find<CheckBox>(win,"OptStartup")!=null&&Find<Button>(win,"UpdateCheckBtn")!=null&&Find<Button>(win,"TvPairBtn")!=null,"startup, update and TV controls remain on the settings surface");
            // Show a synthetic startup preference in shared screenshots. IsChecked alone doesn't click/save it.
            Find<CheckBox>(win,"OptStartup").IsChecked=false;
            Snap((FrameworkElement)popup.Child,"05-Settings"); popup.IsOpen=false;
            InspectTray();
            var swatches=Find<WrapPanel>(win,"BgSwatches");
            foreach(var preset in Presets)
            {
                PickSwatch(swatches.Children.OfType<Border>().Single(b=>Equals(b.ToolTip,preset[0])));
                Layout(win);
                CheckColour(win,preset[1],preset[0]+" preset applies, saves and leaves panel glass black");
                SaveRestartFixture(preset[1]);
            }
            Func<Border> custom=()=>swatches.Children.OfType<Border>().Last();
            EditCustomColour(win,custom(),"#210D28",false); Layout(win);
            CheckColour(win,"#1E0E10","cancel restores the prior colour without saving the live preview");
            foreach(var hex in new[]{"#210D28","#000044"})
            {
                EditCustomColour(win,custom(),hex,true); Layout(win);
                CheckColour(win,hex,"custom "+hex+" applies, saves and leaves panel glass black");
                SaveRestartFixture(hex);
            }
            var saved=Store.Load().Find("Streaming");
            Check(saved!=null&&saved.SetChannels&&saved.SetSpatial,"edits survive a reload of the isolated portable profile store");
            var existing=app.Windows.Cast<Window>().ToArray();
            var emptyUi=new MainUi(new Store(),true);
            var empty=app.Windows.Cast<Window>().Single(other=>!existing.Contains(other));
            Check(Find<FrameworkElement>(empty,"EmptyState").Visibility==Visibility.Visible && Find<FrameworkElement>(empty,"Detail").Visibility==Visibility.Collapsed,"fresh portable install presents the original empty-state workflow");
            Check(Find<Button>(empty,"NewBtn").Style==empty.FindResource("AccentBtn") && Find<TextBlock>(empty,"ProfileCount").Text=="00","saving a setup is the only primary action with no profiles");
            GC.KeepAlive(emptyUi);
            result=0;Console.WriteLine(passed+" preview checks passed.");
        }
        catch(Exception ex){Console.Error.WriteLine(ex);result=1;}
        finally{app.Shutdown();}
    }
    static void VerifyRestart(string hex)
    {
        var app=Application.Current;
        try
        {
            var win=ShowOffscreen(app);
            CheckColour(win,hex,hex+" survives a fresh app launch without tinting the screens");
            result=0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);result=1;}
        finally{app.Shutdown();}
    }
    [STAThread] static int Main(string[] args)
    {
        if(Environment.GetEnvironmentVariable("DISPLAYSWAP_DEMO")!="1") {Console.Error.WriteLine("Refusing to touch live hardware: demo mode is required.");return 2;}
        if(!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,".ui-smoke-fixture"))) {Console.Error.WriteLine("Scratch directory marker is missing.");return 2;}
        if(args.Length==2 && args[0]=="--verify-theme")
        {
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>VerifyRestart(args[1])));
            Program.Main(new[]{"--tray"}); return result;
        }
        output=args.Length>0?args[0]:null;if(output!=null)Directory.CreateDirectory(output);
        if(File.Exists(Store.FilePath)) {Console.Error.WriteLine("Will not overwrite an existing portable profile store.");return 2;}
        var sample=Sample();sample.Save();
        if(output!=null)File.Copy(Store.FilePath,Path.Combine(output,"sample-profiles.json"),true);
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(Inspected));
        Program.Main(new[]{"--tray"});return result;
    }
}
