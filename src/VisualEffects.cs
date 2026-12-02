using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace L1nyux {
public static class VisualEffects {
    public static OpticsLevel CurrentOptics=OpticsLevel.Full;
    internal static bool AllowsMotion {get{return CurrentOptics!=OpticsLevel.Quiet && SystemParameters.ClientAreaAnimation;}}

    public static Color ParseColor(string hex,Color fallback) {
        try {
            var obj=ColorConverter.ConvertFromString(hex);
            return obj is Color?(Color)obj:fallback;
        } catch(Exception) {
            return fallback;
        }
    }

    public static Color Blend(Color a,Color b,double t) {
        if(t<0)t=0;else if(t>1)t=1;
        return Color.FromArgb(
            (byte)(a.A+(b.A-a.A)*t),
            (byte)(a.R+(b.R-a.R)*t),
            (byte)(a.G+(b.G-a.G)*t),
            (byte)(a.B+(b.B-a.B)*t));
    }

    static TranslateTransform EnsureTranslateTransform(UIElement el) {
        var existing=el.RenderTransform as TranslateTransform;
        if(existing!=null) return existing;
        var group=el.RenderTransform as TransformGroup;
        if(group!=null) {
            foreach(var item in group.Children) {
                var tr=item as TranslateTransform;
                if(tr!=null) return tr;
            }
            var added=new TranslateTransform();
            group.Children.Add(added);
            return added;
        }
        var created=new TranslateTransform();
        el.RenderTransform=created;
        return created;
    }

    static ScaleTransform EnsureScaleTransform(UIElement el) {
        var existing=el.RenderTransform as ScaleTransform;
        if(existing!=null) return existing;
        var group=el.RenderTransform as TransformGroup;
        if(group!=null) {
            foreach(var item in group.Children) {
                var sc=item as ScaleTransform;
                if(sc!=null) return sc;
            }
            var added=new ScaleTransform(1,1);
            group.Children.Add(added);
            return added;
        }
        var created=new ScaleTransform(1,1);
        el.RenderTransform=created;
        return created;
    }

    internal static DoubleAnimation EaseOut(double from,double to,int durationMs) {
        return new DoubleAnimation(from,to,TimeSpan.FromMilliseconds(durationMs)) {
            EasingFunction=new CubicEase {EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop
        };
    }

    internal static void ResetEntrance(UIElement el) {
        el.BeginAnimation(UIElement.OpacityProperty,null);
        var tr=el.RenderTransform as TranslateTransform;
        if(tr==null)return;
        tr.BeginAnimation(TranslateTransform.XProperty,null);
        tr.BeginAnimation(TranslateTransform.YProperty,null);
    }

    internal static void AnimateEntrance(UIElement el,double offsetX,double offsetY,double opacity,int durationMs) {
        var tr=EnsureTranslateTransform(el);
        el.BeginAnimation(UIElement.OpacityProperty,EaseOut(opacity,1,durationMs));
        tr.BeginAnimation(TranslateTransform.XProperty,offsetX==0?null:EaseOut(offsetX,0,durationMs));
        tr.BeginAnimation(TranslateTransform.YProperty,offsetY==0?null:EaseOut(offsetY,0,durationMs));
    }

    internal static Brush TransitionBrush(Brush brush,string hex,int durationMs) {
        var target=ParseColor(hex,Colors.Transparent);
        var solid=brush as SolidColorBrush;
        if(solid==null || solid.IsFrozen) return new SolidColorBrush(target);
        TransitionColor(solid,SolidColorBrush.ColorProperty,target,durationMs);
        return solid;
    }

    static void TransitionColor(Animatable element,DependencyProperty property,Color target,int durationMs) {
        if((Color)element.GetAnimationBaseValue(property)==target) {
            if(!AllowsMotion)element.BeginAnimation(property,null);
            return;
        }
        var from=(Color)element.GetValue(property);
        element.SetValue(property,target);
        element.BeginAnimation(property,durationMs>0 && from!=target
            ?new ColorAnimation(from,target,TimeSpan.FromMilliseconds(durationMs)) {
                EasingFunction=new CubicEase {EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop
            }:null);
    }

    public static void AttachPrismRim(Border card,Func<Color> accentColor,Func<Brush> restBrush) {
        if(card==null || accentColor==null || restBrush==null) return;
        card.MouseMove+=(s,e)=>{
            if(CurrentOptics!=OpticsLevel.Full) return;
            if(card.IsKeyboardFocusWithin) return;
            double w=card.ActualWidth,h=card.ActualHeight;
            if(w<=1 || h<=1) return;
            Point pos=e.GetPosition(card);
            double rx=Math.Max(0,Math.Min(1,pos.X/w));
            double ry=Math.Max(0,Math.Min(1,pos.Y/h));
            Color baseColor=Colors.Gray;
            var solid=restBrush() as SolidColorBrush;
            if(solid!=null) baseColor=solid.Color;
            Color accent=accentColor();
            Color highlight=Blend(baseColor,accent,0.58);
            var rim=new RadialGradientBrush {
                GradientOrigin=new Point(rx,ry),
                Center=new Point(rx,ry),
                RadiusX=0.45,
                RadiusY=0.65
            };
            rim.GradientStops.Add(new GradientStop(highlight,0.0));
            rim.GradientStops.Add(new GradientStop(Blend(baseColor,accent,0.22),0.55));
            rim.GradientStops.Add(new GradientStop(baseColor,1.0));
            card.BorderBrush=rim;
        };
        card.MouseLeave+=(s,e)=>{
            if(!card.IsKeyboardFocusWithin) card.BorderBrush=restBrush();
        };
    }

    public static void AttachTactilePress(Button button) {
        if(button==null) return;
        button.RenderTransformOrigin=new Point(0.5,0.5);
        Action<bool> scaleTo=pressed=>{
            if(CurrentOptics==OpticsLevel.Quiet) {
                var sc0=button.RenderTransform as ScaleTransform;
                if(sc0!=null) { sc0.BeginAnimation(ScaleTransform.ScaleXProperty,null); sc0.BeginAnimation(ScaleTransform.ScaleYProperty,null); sc0.ScaleX=1; sc0.ScaleY=1; }
                return;
            }
            var sc=EnsureScaleTransform(button);
            double target=pressed?0.97:1.0;
            var dur=new Duration(TimeSpan.FromMilliseconds(pressed?70:190));
            IEasingFunction ease=pressed
                ?(IEasingFunction)new CubicEase { EasingMode=EasingMode.EaseOut }
                :new BackEase { Amplitude=0.22, EasingMode=EasingMode.EaseOut };
            sc.BeginAnimation(ScaleTransform.ScaleXProperty,new DoubleAnimation(target,dur) { EasingFunction=ease });
            sc.BeginAnimation(ScaleTransform.ScaleYProperty,new DoubleAnimation(target,dur) { EasingFunction=ease });
        };
        button.PreviewMouseLeftButtonDown+=(s,e)=>scaleTo(true);
        button.PreviewMouseLeftButtonUp+=(s,e)=>scaleTo(false);
        button.MouseLeave+=(s,e)=>scaleTo(false);
    }

    public static void UpdateHorizonAura(Border aura,string accentHex,bool dark,bool streaming,int accentTransitionMs=0) {
        if(aura==null) return;
        if(CurrentOptics!=OpticsLevel.Full) {
            aura.BeginAnimation(UIElement.OpacityProperty,null);
            aura.Visibility=Visibility.Collapsed;
            return;
        }
        Color accent=ParseColor(accentHex,Color.FromRgb(30,122,86));
        var colors=new[]{Color.FromArgb((byte)(dark?175:125),accent.R,accent.G,accent.B),
            Color.FromArgb((byte)(dark?55:35),accent.R,accent.G,accent.B),Color.FromArgb(0,accent.R,accent.G,accent.B)};
        var brush=aura.Background as RadialGradientBrush;
        if(brush==null) {
            brush=new RadialGradientBrush {
                Center=new Point(0.5,0.0),GradientOrigin=new Point(0.5,0.0),RadiusX=0.72,RadiusY=1.0
            };
            brush.GradientStops.Add(new GradientStop(colors[0],0));
            brush.GradientStops.Add(new GradientStop(colors[1],0.45));
            brush.GradientStops.Add(new GradientStop(colors[2],1));
            aura.Background=brush;
        } else {
            for(int i=0;i<colors.Length;i++)
                TransitionColor(brush.GradientStops[i],GradientStop.ColorProperty,colors[i],accentTransitionMs);
        }
        aura.Visibility=Visibility.Visible;
        double rest=dark?0.16:0.09;
        bool pulse=streaming && AllowsMotion;
        if(pulse==aura.HasAnimatedProperties && (double)aura.GetAnimationBaseValue(UIElement.OpacityProperty)==rest)return;
        aura.Opacity=rest;
        if(pulse) {
            double peak=dark?0.24:0.15;
            var anim=new DoubleAnimation(rest,peak,new Duration(TimeSpan.FromMilliseconds(2600))) {
                AutoReverse=true,
                RepeatBehavior=RepeatBehavior.Forever,
                EasingFunction=new SineEase { EasingMode=EasingMode.EaseInOut }
            };
            aura.BeginAnimation(UIElement.OpacityProperty,anim);
        } else {
            aura.BeginAnimation(UIElement.OpacityProperty,null);
        }
    }

    public static void SetSemanticEdgeAura(Border edge,string state,string accentHex) {
        if(edge==null) return;
        edge.BeginAnimation(UIElement.OpacityProperty,null);
        var existingBrush=edge.Background as LinearGradientBrush;
        if(existingBrush!=null) existingBrush.BeginAnimation(Brush.RelativeTransformProperty,null);

        if(String.IsNullOrEmpty(state) || state=="idle") {
            edge.Visibility=Visibility.Collapsed;
            edge.Opacity=0;
            return;
        }

        if(state=="streaming") {
            Color c=ParseColor(accentHex,Color.FromRgb(52,211,153));
            if(CurrentOptics==OpticsLevel.Quiet) {
                edge.Background=new SolidColorBrush(Color.FromArgb(140,c.R,c.G,c.B));
                edge.Visibility=Visibility.Visible;
                edge.Opacity=0.85;
                return;
            }
            var grad=new LinearGradientBrush { StartPoint=new Point(0,0.5), EndPoint=new Point(1,0.5) };
            grad.GradientStops.Add(new GradientStop(Color.FromArgb(0,c.R,c.G,c.B),0.0));
            grad.GradientStops.Add(new GradientStop(Color.FromArgb(220,c.R,c.G,c.B),0.5));
            grad.GradientStops.Add(new GradientStop(Color.FromArgb(0,c.R,c.G,c.B),1.0));
            var tr=new TranslateTransform(-0.8,0);
            grad.RelativeTransform=tr;
            edge.Background=grad;
            edge.Visibility=Visibility.Visible;
            edge.Opacity=1;
            tr.BeginAnimation(TranslateTransform.XProperty,new DoubleAnimation(-0.8,0.8,new Duration(TimeSpan.FromMilliseconds(1400))) {
                RepeatBehavior=RepeatBehavior.Forever,
                EasingFunction=new SineEase { EasingMode=EasingMode.EaseInOut }
            });
            return;
        }

        Color edgeColor=state=="approval"
            ?Color.FromRgb(245,158,11)
            :state=="error"
            ?Color.FromRgb(239,68,68)
            :Color.FromRgb(52,211,153);
        var staticGrad=new LinearGradientBrush { StartPoint=new Point(0,0.5), EndPoint=new Point(1,0.5) };
        staticGrad.GradientStops.Add(new GradientStop(Color.FromArgb(30,edgeColor.R,edgeColor.G,edgeColor.B),0.0));
        staticGrad.GradientStops.Add(new GradientStop(Color.FromArgb(225,edgeColor.R,edgeColor.G,edgeColor.B),0.5));
        staticGrad.GradientStops.Add(new GradientStop(Color.FromArgb(30,edgeColor.R,edgeColor.G,edgeColor.B),1.0));
        edge.Background=staticGrad;
        edge.Visibility=Visibility.Visible;

        if(state=="done") {
            if(CurrentOptics==OpticsLevel.Quiet) {
                edge.Visibility=Visibility.Collapsed;
                edge.Opacity=0;
                return;
            }
            var fade=new DoubleAnimation(1,0,new Duration(TimeSpan.FromMilliseconds(850))) {
                EasingFunction=new CubicEase { EasingMode=EasingMode.EaseOut }
            };
            fade.Completed+=(s,e)=>{
                if(edge.Background==staticGrad) {
                    edge.Visibility=Visibility.Collapsed;
                    edge.Opacity=0;
                }
            };
            edge.BeginAnimation(UIElement.OpacityProperty,fade);
            return;
        }

        if(CurrentOptics==OpticsLevel.Quiet) {
            edge.Opacity=0.85;
        } else {
            edge.Opacity=0;
            edge.BeginAnimation(UIElement.OpacityProperty,new DoubleAnimation(0,0.9,new Duration(TimeSpan.FromMilliseconds(200))) {
                EasingFunction=new CubicEase { EasingMode=EasingMode.EaseOut }
            });
        }
    }

    public static Border BuildContextVial(out Border fill,out TextBlock pctLabel,bool dark,string accentHex) {
        var capsule=new Border {
            Height=16,
            CornerRadius=new CornerRadius(8),
            BorderThickness=new Thickness(1),
            Padding=new Thickness(2,2,5,2),
            Margin=new Thickness(0,0,10,0),
            VerticalAlignment=VerticalAlignment.Center,
            Background=UiChrome.Ink(dark?"#131820":"#EEF2EE"),
            BorderBrush=UiChrome.Ink(dark?"#2D3642":"#D2DBD4"),
            Cursor=Cursors.Hand
        };
        var row=new StackPanel { Orientation=Orientation.Horizontal, VerticalAlignment=VerticalAlignment.Center };
        var well=new Grid { Width=54, Height=10, VerticalAlignment=VerticalAlignment.Center };
        var track=new Border {
            CornerRadius=new CornerRadius(5),
            Background=UiChrome.Ink(dark?"#1D2530":"#DCE3DD")
        };
        fill=new Border {
            Width=0,
            Height=10,
            CornerRadius=new CornerRadius(5),
            HorizontalAlignment=HorizontalAlignment.Left,
            Background=UiChrome.Ink(accentHex)
        };
        var glassGloss=new Border {
            Height=1,
            Margin=new Thickness(3,1,3,0),
            VerticalAlignment=VerticalAlignment.Top,
            CornerRadius=new CornerRadius(1),
            Background=new SolidColorBrush(Color.FromArgb((byte)(dark?55:110),255,255,255)),
            IsHitTestVisible=false
        };
        well.Children.Add(track);
        well.Children.Add(fill);
        well.Children.Add(glassGloss);
        row.Children.Add(well);

        pctLabel=new TextBlock {
            Text="0%",
            FontSize=10.5,
            FontFamily=UiChrome.MonoFont,
            Foreground=UiChrome.Ink(dark?"#9AA8B6":"#56635B"),
            Margin=new Thickness(5,0,0,0),
            VerticalAlignment=VerticalAlignment.Center
        };
        row.Children.Add(pctLabel);
        capsule.Child=row;
        return capsule;
    }

    public static void UpdateContextVial(Border fill,TextBlock pctLabel,double ratio,string accentHex) {
        if(fill==null) return;
        double clamped=Math.Max(0,Math.Min(1.0,ratio));
        double targetWidth=clamped<=0?0:Math.Max(6,54.0*clamped);
        string colorHex=clamped>=0.85?"#C23B2B":clamped>=0.65?"#D97706":accentHex;
        fill.Background=UiChrome.Ink(colorHex);
        if(pctLabel!=null) {
            int pct=(int)Math.Round(clamped*100);
            pctLabel.Text=pct+"%";
            if(clamped>=0.65) pctLabel.Foreground=UiChrome.Ink(colorHex);
            else pctLabel.SetResourceReference(TextBlock.ForegroundProperty,"TextMuted");
        }
        if(CurrentOptics==OpticsLevel.Quiet) {
            fill.BeginAnimation(FrameworkElement.WidthProperty,null);
            fill.Width=targetWidth;
        } else {
            double from=Double.IsNaN(fill.Width)?0:fill.Width;
            fill.BeginAnimation(FrameworkElement.WidthProperty,new DoubleAnimation(from,targetWidth,new Duration(TimeSpan.FromMilliseconds(220))) {
                EasingFunction=new CubicEase { EasingMode=EasingMode.EaseOut }
            });
        }
    }

    public static UIElement BuildStreamingCrystalDot(string accentHex) {
        var diamond=new Rectangle {
            Width=7,
            Height=7,
            RadiusX=1.5,
            RadiusY=1.5,
            Fill=UiChrome.Ink(accentHex),
            RenderTransformOrigin=new Point(0.5,0.5),
            RenderTransform=new RotateTransform(45),
            Margin=new Thickness(0,0,7,0),
            VerticalAlignment=VerticalAlignment.Center
        };
        if(CurrentOptics!=OpticsLevel.Quiet) {
            diamond.Loaded+=(s,e)=>diamond.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0.38,1.0,new Duration(TimeSpan.FromMilliseconds(900))) {
                    AutoReverse=true,
                    RepeatBehavior=RepeatBehavior.Forever,
                    EasingFunction=new SineEase { EasingMode=EasingMode.EaseInOut }
                });
            diamond.Unloaded+=(s,e)=>diamond.BeginAnimation(UIElement.OpacityProperty,null);
        }
        return diamond;
    }
}
}
