using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Data;
using System.Windows.Threading;

public class Entry {
 public bool Selected {get;set;}=true;
 public string Path {get;set;}="";
 public string Status {get;set;}="";
 public long Size {get;set;}
 public DateTime Modified {get;set;}
}
public class MainWindow : Window {
 readonly TextBox source=new(), target=new();
 readonly CheckBox hash=new(){Content="SHA-256 content comparison"};
 readonly DataGrid grid=new(){AutoGenerateColumns=false,CanUserAddRows=false};
 readonly ObservableCollection<Entry> entries=new();
 readonly TextBlock status=new(){Text="Ready"};
 readonly TextBox log=new(){IsReadOnly=true,AcceptsReturn=true,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Height=100};
 readonly ProgressBar progress=new(){Height=8};
 readonly Button compare=new(){Content="Compare Files"}, copy=new(){Content="Copy Selected"}, cancel=new(){Content="Cancel",IsEnabled=false};
 CancellationTokenSource? cts;
 string scannedSource="",scannedTarget="";
 static string Settings=>System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"FileSyncManager","folders.txt");
 [STAThread] public static void Main(){new Application().Run(new MainWindow());}
 public MainWindow(){
 Title="File Sync Manager v1.0.0"; Width=1000; Height=700; MinWidth=650; MinHeight=450;
 Background=new SolidColorBrush(Color.FromRgb(25,27,32)); Foreground=Brushes.White;
 var panel=new DockPanel{Margin=new Thickness(16)}; Content=panel;
 var top=new StackPanel(); DockPanel.SetDock(top,Dock.Top);panel.Children.Add(top);
 void Folder(string label,TextBox box){top.Children.Add(new TextBlock{Text=label});var row=new DockPanel{Margin=new Thickness(0,4,0,8)};var b=new Button{Content="Browse...",Width=90};DockPanel.SetDock(b,Dock.Right);row.Children.Add(b);row.Children.Add(box);top.Children.Add(row);b.Click+=(_,_)=>{using var d=new System.Windows.Forms.FolderBrowserDialog();if(d.ShowDialog()==System.Windows.Forms.DialogResult.OK)box.Text=d.SelectedPath;};}
 Folder("Source Folder",source);Folder("Target Folder",target);
 hash.Foreground=Brushes.White;top.Children.Add(hash);
 var buttons=new StackPanel{Orientation=Orientation.Horizontal};top.Children.Add(buttons);
 foreach(var b in new[]{compare,copy,cancel}){b.Margin=new Thickness(0,8,8,8);b.Padding=new Thickness(12,6,12,6);buttons.Children.Add(b);}
 var all=new Button{Content="Select All"};var none=new Button{Content="Clear Selection"};buttons.Children.Add(all);buttons.Children.Add(none);
 all.Click+=(_,_)=>{foreach(var e in entries)e.Selected=true;grid.Items.Refresh();};none.Click+=(_,_)=>{foreach(var e in entries)e.Selected=false;grid.Items.Refresh();};
 var bottom=new StackPanel();DockPanel.SetDock(bottom,Dock.Bottom);panel.Children.Add(bottom);bottom.Children.Add(status);bottom.Children.Add(progress);bottom.Children.Add(log);
 grid.ItemsSource=entries;grid.Columns.Add(new DataGridCheckBoxColumn{Header="Copy",Binding=new Binding("Selected")});
 foreach(var p in new[]{"Status","Path","Size","Modified"})grid.Columns.Add(new DataGridTextColumn{Header=p,Binding=new Binding(p),IsReadOnly=true,Width=p=="Path"?new DataGridLength(1,DataGridLengthUnitType.Star):DataGridLength.Auto});
 panel.Children.Add(grid);
 compare.Click+=async(_,_)=>await Run(false);copy.Click+=async(_,_)=>await Run(true);cancel.Click+=(_,_)=>cts?.Cancel();
 try{var a=File.ReadAllLines(Settings);source.Text=a[0];target.Text=a[1];}catch{}
 }
 static string Root(string p)=>System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(p));
 static bool Inside(string a,string b)=>a.Equals(b,StringComparison.OrdinalIgnoreCase)||a.StartsWith(System.IO.Path.EndsInDirectorySeparator(b)?b:b+System.IO.Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
 static void Safe(string p){for(string? q=p;q!=null;q=System.IO.Path.GetDirectoryName(q)){if((File.Exists(q)||Directory.Exists(q))&&(File.GetAttributes(q)&FileAttributes.ReparsePoint)!=0)throw new IOException("Reparse point: "+q);}}
 static byte[] Digest(string p){using var f=File.OpenRead(p);return SHA256.HashData(f);}
 void Note(string s)=>Dispatcher.Invoke(()=>{log.AppendText(s+Environment.NewLine);log.ScrollToEnd();});
 async Task Run(bool copying){
 if(cts!=null)return;
 grid.CommitEdit(DataGridEditingUnit.Cell,true);grid.CommitEdit(DataGridEditingUnit.Row,true);
 string s,t;try{s=Root(source.Text);t=Root(target.Text);if(!Directory.Exists(s)||!Directory.Exists(t)||Inside(s,t)||Inside(t,s))throw new IOException("Choose existing, separate folders.");Safe(s);Safe(t);}catch(Exception e){status.Text=e.Message;return;}
 bool precise=hash.IsChecked==true;var chosen=entries.Where(e=>e.Selected).ToArray();
 if(copying&&(s!=scannedSource||t!=scannedTarget)){status.Text="Compare again first.";return;}
 if(copying&&MessageBox.Show("Copy selected files and overwrite existing target files, including newer target files?","Confirm",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
 if(!copying){entries.Clear();scannedSource="";scannedTarget="";}
 cts=new();var token=cts.Token;compare.IsEnabled=copy.IsEnabled=source.IsEnabled=target.IsEnabled=grid.IsEnabled=false;cancel.IsEnabled=true;progress.IsIndeterminate=true;log.Clear();
 try{
 if(!copying){
 var result=await Task.Run(()=>{var list=new List<Entry>();var stack=new Stack<string>();stack.Push(s);
 while(stack.Count>0){token.ThrowIfCancellationRequested();var dir=stack.Pop();try{foreach(var sub in Directory.EnumerateDirectories(dir)){if((File.GetAttributes(sub)&FileAttributes.ReparsePoint)==0)stack.Push(sub);}
 foreach(var f in Directory.EnumerateFiles(dir)){token.ThrowIfCancellationRequested();try{Safe(f);var rel=System.IO.Path.GetRelativePath(s,f);var dest=System.IO.Path.Combine(t,rel);Safe(dest);var a=new FileInfo(f);var b=new FileInfo(dest);bool exists=b.Exists;bool changed=!exists||a.Length!=b.Length||(precise?!Digest(f).SequenceEqual(Digest(dest)):a.LastWriteTimeUtc!=b.LastWriteTimeUtc);if(changed)list.Add(new Entry{Path=rel,Size=a.Length,Modified=a.LastWriteTime,Status=!exists?"New":b.LastWriteTimeUtc>a.LastWriteTimeUtc?"Target newer":"Changed",Selected=!exists||b.LastWriteTimeUtc<=a.LastWriteTimeUtc});}catch(Exception e){Note(f+": "+e.Message);}}
 }catch(OperationCanceledException){throw;}catch(Exception e){Note(dir+": "+e.Message);}}return list;},token);
 foreach(var e in result)entries.Add(e);scannedSource=s;scannedTarget=t;status.Text=$"{entries.Count} differences";Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Settings)!);File.WriteAllLines(Settings,new[]{s,t});
 }else{
 int ok=0;await Task.Run(()=>{foreach(var e in chosen){token.ThrowIfCancellationRequested();string? temp=null;try{var a=System.IO.Path.Combine(s,e.Path);var b=System.IO.Path.Combine(t,e.Path);Safe(a);Safe(b);Directory.CreateDirectory(System.IO.Path.GetDirectoryName(b)!);temp=b+"."+Guid.NewGuid().ToString("N")+".tmp";using(var input=File.OpenRead(a))using(var output=new FileStream(temp,FileMode.CreateNew)){var buffer=new byte[1024*1024];int n;while((n=input.Read(buffer))>0){token.ThrowIfCancellationRequested();output.Write(buffer,0,n);}}File.SetLastWriteTimeUtc(temp,File.GetLastWriteTimeUtc(a));token.ThrowIfCancellationRequested();File.Move(temp,b,true);ok++;Note("Copied: "+e.Path);}catch(OperationCanceledException){throw;}catch(Exception ex){Note(e.Path+": "+ex.Message);}finally{if(temp!=null&&File.Exists(temp))try{File.Delete(temp);}catch{}}}},token);status.Text=$"Copied {ok}/{chosen.Length}. Compare again.";scannedSource="";
 }
 }catch(OperationCanceledException){status.Text="Cancelled. Compare again.";scannedSource="";}catch(Exception e){status.Text=e.Message;}finally{cts.Dispose();cts=null;compare.IsEnabled=copy.IsEnabled=source.IsEnabled=target.IsEnabled=grid.IsEnabled=true;cancel.IsEnabled=false;progress.IsIndeterminate=false;}
 }
}