#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""外观约束检查：确认「不要修改前端外观」这条硬性约束在结构上可守住。

背景
----
用户对本项目的硬性约束之一是「不要修改前端外观」。
这不能靠「我改了没改」的口头保证，要变成可判定的规则。

本检查盯三件事：

A. **颜色不在窗口里硬编码**
   三态由 ShowResult 选择资源键，调色板定义原始色值；XAML 内联色保留独立基线。
   一旦有人在别处写死颜色，主题化就彻底断了。

B. **XAML 里没有裸的数值尺寸漂移**
   按相对文件名、控件路径、属性名和值核对每次出现（Width/Height/Margin/…），
   即使改用其他窗口已有的值，或同一文件内交换两个控件的取值，也能发现。

C. **三语文件的键集合一致 + 每个窗口的 x:Class 都存在**
   外观的「结构」就是窗口与字符串。缺键会让界面露出裸键名，
   缺 x:Class 会让窗口加载失败。

这里只比布局语义，不比 XML 排版。全文冻结由独立的 uifreeze_check.py 负责。
"""
import io
import os
import re
import sys
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死
from reskeycheck import check_result_colors


P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
if os.path.isdir(os.path.join(P, "Auto7z_WPF", "Auto7z_WPF")):
    SRC = os.path.join(P, "Auto7z_WPF", "Auto7z_WPF")
else:
    SRC = P

# 2.6.0（eed6b57）：关于页两处链接的焦点覆盖层各加 Grid 对齐和 Border 边距；
# 主窗色板原 5 DIP 底部留白拆为 Padding 2 + Margin 3。净增 2×2 + 1。
# 数量的变化说明有人动了布局 —— 这不一定是错，但必须让改动者显式更新这里，
# 从而留下痕迹、让审阅者注意到「外观被动过」。
BASELINE_LAYOUT_ATTRS = 525

# 由 11 份冻结指纹已核对的 XAML 提取；每行是一个控件及其布局属性。
# 旧的 149 种全局「属性名=值」是此表的投影，不再单独维护第二份表。
BASELINE_LAYOUT = {
    'Resources/WindowDirectory/UIResource.xaml': (
        ('/ResourceDictionary[1]/DataTemplate[1]#ActionCaption/AccessText[1]', 'TextAlignment=Center'),
        ('/ResourceDictionary[1]/Style[11]#MainActionStyle/Setter[7]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/ContentPresenter[1]', 'HorizontalAlignment=Center', 'Margin=3,2', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[11]#MainActionStyle/Setter[7]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Border[2]#FocusRing', 'Margin=-2'),
        ('/ResourceDictionary[1]/Style[14]#SettingsTabItemStyle/Setter[4]/Setter.Value[1]/DataTemplate[1]/TextBlock[1]', 'Height=Auto', 'MinHeight=28', 'TextAlignment=Center'),
        ('/ResourceDictionary[1]/Style[14]#SettingsTabItemStyle/Setter[8]/Setter.Value[1]/ControlTemplate[1]/Grid[1]#Grid_SidePanel/ContentPresenter[1]#HeaderContent', 'HorizontalAlignment=Center', 'Margin=4,2', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[15]#SettingsTabControlStyle/Setter[4]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[1]', 'Height=Auto'),
        ('/ResourceDictionary[1]/Style[15]#SettingsTabControlStyle/Setter[4]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[2]', 'Height=*'),
        ('/ResourceDictionary[1]/Style[15]#SettingsTabControlStyle/Setter[4]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Border[1]/ScrollViewer[1]', 'MaxHeight=120'),
        ('/ResourceDictionary[1]/Style[15]#SettingsTabControlStyle/Setter[4]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/ContentPresenter[1]#PART_SelectedContentHost', 'Margin={TemplateBinding Padding}'),
        ('/ResourceDictionary[1]/Style[17]#ScrollThumbStyle/Setter[1]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Border[1]#ThumbInk', 'Margin=3,0'),
        ('/ResourceDictionary[1]/Style[19]#VerticalScrollViewerStyle/Setter[1]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[1]', 'Width=*'),
        ('/ResourceDictionary[1]/Style[19]#VerticalScrollViewerStyle/Setter[1]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[2]', 'Width=Auto'),
        ('/ResourceDictionary[1]/Style[19]#VerticalScrollViewerStyle/Setter[1]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/ScrollContentPresenter[1]#PART_ScrollContentPresenter', 'Margin={TemplateBinding Padding}'),
        ('/ResourceDictionary[1]/Style[19]#VerticalScrollViewerStyle/Setter[1]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/ScrollBar[1]#PART_VerticalScrollBar', 'HorizontalAlignment=Right', 'Margin=0,2,1,2', 'MaxWidth=10', 'MinWidth=10', 'Width=10'),
        ('/ResourceDictionary[1]/Style[29]#MainCheckBoxStyle/Setter[9]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[1]', 'Width=Auto'),
        ('/ResourceDictionary[1]/Style[29]#MainCheckBoxStyle/Setter[9]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[2]', 'Width=*'),
        ('/ResourceDictionary[1]/Style[29]#MainCheckBoxStyle/Setter[9]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Grid[1]', 'Height=14', 'Margin=0,0,4,0', 'Width=14'),
        ('/ResourceDictionary[1]/Style[29]#MainCheckBoxStyle/Setter[9]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Grid[1]/Path[1]#Tick', 'HorizontalAlignment=Center', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[29]#MainCheckBoxStyle/Setter[9]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Grid[1]/Border[2]#Ring', 'Margin=-3'),
        ('/ResourceDictionary[1]/Style[29]#MainCheckBoxStyle/Setter[9]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/ContentPresenter[1]', 'VerticalAlignment={TemplateBinding VerticalContentAlignment}'),
        ('/ResourceDictionary[1]/Style[30]#MainTextBoxStyle/Setter[7]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/ScrollViewer[1]#PART_ContentHost', 'Margin=1'),
        ('/ResourceDictionary[1]/DataTemplate[2]#ComboTextTemplate/TextBlock[1]', 'Height=Auto', 'MinHeight=28'),
        ('/ResourceDictionary[1]/Style[31]#MainComboItemStyle/Setter[5]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Border[1]#Item', 'Margin=0,1', 'MinHeight=32', 'Padding=9,1,32,1'),
        ('/ResourceDictionary[1]/Style[31]#MainComboItemStyle/Setter[5]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Border[1]#Item/ContentPresenter[1]', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[31]#MainComboItemStyle/Setter[5]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Path[1]#SelectedMark', 'HorizontalAlignment=Right', 'Margin=0,0,10,0', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[32]#MainComboBoxStyle/Setter[8]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/ContentPresenter[1]#SelectionContent', 'Margin=6,0,19,0', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[32]#MainComboBoxStyle/Setter[8]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Path[1]#Chevron', 'HorizontalAlignment=Right', 'Margin=0,0,7,0', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[32]#MainComboBoxStyle/Setter[8]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/Popup[1]#PART_Popup/Border[1]', 'MaxHeight={TemplateBinding MaxDropDownHeight}', 'MaxWidth=360', 'MinWidth={TemplateBinding ActualWidth}', 'Padding=5'),
        ('/ResourceDictionary[1]/Style[41]#OperationMenuButtonStyle/Setter[8]/Setter.Value[1]/ControlTemplate[1]/Border[1]/Grid[1]/Path[1]#ModeCheck', 'HorizontalAlignment=Left', 'Margin=8,0,0,0', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[41]#OperationMenuButtonStyle/Setter[8]/Setter.Value[1]/ControlTemplate[1]/Border[1]/Grid[1]/TextBlock[1]#ModeCaption', 'Height=Auto', 'HorizontalAlignment=Center', 'Margin=21,0', 'MinHeight=28', 'Padding=0,6', 'TextAlignment=Center', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[41]#OperationMenuButtonStyle/Setter[8]/Setter.Value[1]/ControlTemplate[1]/Border[1]/Grid[1]/Border[2]#FocusRing', 'Margin=-2'),
        ('/ResourceDictionary[1]/DataTemplate[3]#AlgorithmItemTemplate/TextBlock[1]', 'Height=Auto', 'MinHeight=28', 'VerticalAlignment=Center'),
        ('/ResourceDictionary[1]/Style[51]#AppearanceButton/Setter[9]/Setter.Value[1]/ControlTemplate[1]/Grid[1]/ContentPresenter[1]', 'HorizontalAlignment=Center', 'VerticalAlignment={TemplateBinding VerticalContentAlignment}'),
        ('/ResourceDictionary[1]/Style[62]#TaskProgressStyle/Setter[1]/Setter.Value[1]/ControlTemplate[1]/Grid[1]#PART_Track/Border[2]#PART_Indicator', 'HorizontalAlignment=Left'),
    ),
    'Views/AboutWindow.xaml': (
        ('/Window[1]#Auto7z_About', 'MaxWidth=520', 'MinHeight=260', 'MinWidth=260', 'Width=520'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]', 'Margin=9'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[1]', 'Height=Auto'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[2]', 'Height=*'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[3]', 'Height=Auto'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[4]', 'Height=Auto'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#CloseButton', 'Height=26', 'Width=26'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#CloseButton/Path[1]', 'HorizontalAlignment=Center', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#MinimizeButton', 'Height=26', 'Margin=5,0', 'Width=26'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#MinimizeButton/Path[1]', 'HorizontalAlignment=Center', 'Margin=0,0,0,2', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/DockPanel[1]/TextBlock[1]#Auto7zTitle', 'Height=Auto', 'HorizontalAlignment=Left', 'MinHeight=28'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]', 'Margin=0,5,0,7'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]', 'HorizontalAlignment=Center', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]/DockPanel[1]', 'HorizontalAlignment=Center', 'Margin=0,0,0,5'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]/DockPanel[1]/Image[1]#MainImage', 'Height=60', 'Width=60'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]/DockPanel[1]/TextBlock[1]', 'FontSize=30', 'Height=Auto', 'Margin=10,0,0,0', 'MinHeight=28', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]/Grid[1]', 'HorizontalAlignment=Center'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]/Grid[1]/{clr-namespace:Auto7z_WPF}AboutLink[1]#GithubLink', 'FontSize=15', 'Height=Auto', 'HorizontalAlignment=Center', 'MinHeight=28'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]/Grid[1]/Border[1]', 'Margin=-5,-2'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]/Grid[2]', 'HorizontalAlignment=Center'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]/Grid[2]/{clr-namespace:Auto7z_WPF}AboutLink[1]#LicenseLink', 'FontSize=15', 'Height=Auto', 'HorizontalAlignment=Center', 'MinHeight=28'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Border[1]/StackPanel[1]/Grid[2]/Border[1]', 'Margin=-5,-2'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/Button[1]#ConfirmButton', 'Height=Auto', 'HorizontalAlignment=Center', 'MinHeight=28', 'MinWidth=96'),
        ('/Window[1]#Auto7z_About/Border[1]#WindowBorder/Grid[1]/TextBlock[1]#CopyRightText', 'FontSize=12', 'Height=Auto', 'Margin=8,2,8,0', 'MinHeight=28', 'Padding=0,6', 'TextAlignment=Center'),
    ),
    'Views/MainWindow.xaml': (
        ('/Window[1]#Auto7z', 'Height=260', 'Width=520'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid.ColumnDefinitions[1]/ColumnDefinition[1]', 'Width=*'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid.ColumnDefinitions[1]/ColumnDefinition[2]', 'Width=*'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid', 'Margin=10'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[1]', 'Height=Auto'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[2]', 'Height=*'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[3]', 'Height=Auto'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/StackPanel[1]', 'HorizontalAlignment=Left', 'Margin=0,0,66,0', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/StackPanel[1]/TextBlock[1]#Auto7zTitle', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/StackPanel[2]', 'HorizontalAlignment=Right', 'Margin=0', 'VerticalAlignment=Top'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/StackPanel[2]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#MinimizeButton', 'Height=26', 'Width=26'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/StackPanel[2]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#MinimizeButton/Path[1]', 'HorizontalAlignment=Center', 'Margin=0,0,0,2', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/StackPanel[2]/Grid[1]', 'Width=5'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/StackPanel[2]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#CloseButton', 'Height=26', 'Width=26'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/StackPanel[2]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#CloseButton/Path[1]', 'HorizontalAlignment=Center', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/ScrollViewer[1]/Grid[1]/StackPanel[1]#ImagePanel', 'HorizontalAlignment=Center', 'Margin=0', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/ScrollViewer[1]/Grid[1]/StackPanel[1]#ImagePanel/Image[1]#MainImage', 'HorizontalAlignment=Center', 'Margin=0,12,0,0', 'VerticalAlignment=Center', 'Width=80'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/ScrollViewer[1]/Grid[1]/StackPanel[1]#ImagePanel/TextBlock[1]#MainText', 'Height=Auto', 'HorizontalAlignment=Center', 'MinHeight=28', 'TextAlignment=Center', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/ScrollViewer[1]/Grid[1]/StackPanel[2]#ModePanel', 'HorizontalAlignment=Center', 'Margin=0,2', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/ScrollViewer[1]/Grid[1]/StackPanel[2]#ModePanel/Grid[1]', 'Height=10'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/ScrollViewer[1]/Grid[1]/StackPanel[2]#ModePanel/Grid[2]', 'Height=10'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/Grid[1]', 'VerticalAlignment=Bottom'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[1]', 'Width=*'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[2]', 'Width=12'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[3]', 'Width=*'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/Grid[1]/Button[1]#AboutButton', 'Height=Auto', 'HorizontalAlignment=Left', 'MinHeight=28', 'MinWidth=90'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/Grid[1]#MainGrid/Grid[1]/Button[2]#SettingButton', 'Height=Auto', 'HorizontalAlignment=Right', 'MinHeight=28', 'MinWidth=90'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel', 'Margin=0', 'Padding=0,0,1,0'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]', 'Margin=0,2'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]', 'Margin=5', 'Padding=2'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]', 'Margin=8,5,4,6'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/CheckBox[1]#CheckBox_TopMost', 'HorizontalAlignment=Left'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/CheckBox[2]#CheckBox_AutoSave', 'HorizontalAlignment=Left'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/CheckBox[3]#CheckBox_Portable', 'HorizontalAlignment=Left'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/Grid[1]', 'Margin=3,5'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[1]', 'Width=*'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[2]', 'Width=Auto'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/Grid[1]/TextBlock[1]#RuntimeLabel', 'Height=Auto', 'MinHeight=28', 'MinWidth=38'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/Grid[1]/ComboBox[1]#ComboBox_RuntimeMode', 'Height=Auto', 'HorizontalAlignment=Right', 'MinHeight=28', 'Width=124'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[1]', 'Margin=3,3,3,5'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[1]/TextBlock[1]#OutputPathLabel', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[1]', 'Width=*'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[2]', 'Width=4'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[3]', 'Width=Auto'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[1]/Grid[1]/TextBox[1]#TextBox_FilePath', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[1]/Grid[1]/Button[1]#BrowseButton', 'Height=Auto', 'MaxWidth=88', 'MinHeight=28', 'MinWidth=38'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]', 'Margin=-3,5,0,0'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/DockPanel[1]', 'Margin=4,0,0,0', 'MinHeight=35'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/DockPanel[1]/Button[1]#ThemeReset', 'FontSize=11', 'Height=Auto', 'MaxWidth=112', 'MinHeight=28', 'MinWidth=68', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/DockPanel[1]/Button[1]#ThemeReset/DockPanel[1]', 'Margin=5,0'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/DockPanel[1]/Button[1]#ThemeReset/DockPanel[1]/TextBlock[1]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/DockPanel[1]/TextBlock[1]', 'FontSize=13', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]', 'Padding=0,0,0,2'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/DockPanel[1]', 'Margin=9,0', 'MinHeight=30'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/DockPanel[1]/TextBlock[1]', 'FontSize=13', 'Height=Auto', 'MaxWidth=96', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/DockPanel[1]/TextBlock[2]#ThemeStatus', 'FontSize=11', 'Height=Auto', 'Margin=6,0,0,0', 'MinHeight=28', 'TextAlignment=Right'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/Border[1]', 'Margin=9,0', 'Padding=2'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/Border[1]/UniformGrid[1]', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/Border[1]/UniformGrid[1]/Button[1]#ThemeLight', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/Border[1]/UniformGrid[1]/Button[1]#ThemeLight/DockPanel[1]/TextBlock[1]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/Border[1]/UniformGrid[1]/Button[2]#ThemeDark', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/Border[1]/UniformGrid[1]/Button[2]#ThemeDark/DockPanel[1]/TextBlock[1]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/Border[1]/UniformGrid[1]/Button[3]#ThemeAuto', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/Border[1]/UniformGrid[1]/Button[3]#ThemeAuto/DockPanel[1]/TextBlock[1]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/Border[2]', 'Height=1', 'Margin=9,8,9,0'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/DockPanel[2]', 'Margin=9,0', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/DockPanel[2]/TextBlock[1]', 'FontSize=13', 'Height=Auto', 'MaxWidth=96', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/DockPanel[2]/TextBlock[2]#ThemeCurrent', 'FontSize=12', 'Height=Auto', 'Margin=6,0,0,0', 'MinHeight=28', 'Padding=0,7', 'TextAlignment=Right'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/UniformGrid[1]#ThemeSwatches', 'Margin=0,0,0,3', 'MinHeight=54'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/UniformGrid[1]#ThemeSwatches/{http://schemas.microsoft.com/expression/blend/2008}TextBlock[1]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/UniformGrid[1]#ThemeSwatches/{http://schemas.microsoft.com/expression/blend/2008}TextBlock[2]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/UniformGrid[1]#ThemeSwatches/{http://schemas.microsoft.com/expression/blend/2008}TextBlock[3]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/UniformGrid[1]#ThemeSwatches/{http://schemas.microsoft.com/expression/blend/2008}TextBlock[4]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[1]#TabGR_SidePanel/ScrollViewer[1]/StackPanel[1]/StackPanel[2]/Border[1]/StackPanel[1]/UniformGrid[1]#ThemeSwatches/{http://schemas.microsoft.com/expression/blend/2008}TextBlock[5]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]', 'Margin=6,2,6,5'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[1]/TextBlock[1]#VolumeLabel', 'Height=Auto', 'MinHeight=28', 'MinWidth=70'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[1]/DockPanel[1]/TextBox[1]#TextBox_Volume', 'Height=Auto', 'MinHeight=28', 'Width=90'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[1]/DockPanel[1]/Path[1]', 'Margin=2,0', 'VerticalAlignment=Center'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[1]/DockPanel[1]/TextBlock[1]', 'Height=Auto', 'Margin=4,0,0,0', 'MinHeight=28'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[2]/TextBlock[1]#FormatLabel', 'Height=Auto', 'MinHeight=28', 'MinWidth=70'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[2]/ComboBox[1]#ComboBox_Format', 'Height=Auto', 'MinHeight=28', 'Width=130'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[3]#CompressionOptionsRow/TextBlock[1]', 'Height=Auto', 'MinHeight=28', 'MinWidth=70'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[4]#FileNameEncryptionRow/TextBlock[1]', 'Height=Auto', 'MinHeight=28', 'MinWidth=70'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[5]/TextBlock[1]#ZipPasswordLabel', 'Height=Auto', 'MinHeight=28', 'MinWidth=70'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[5]/TextBox[1]#ZipPasswordInput', 'Height=Auto', 'MinHeight=28', 'Width=130'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[6]/TextBlock[1]#LevelLabel', 'Height=Auto', 'MinHeight=28', 'MinWidth=70'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[6]/ComboBox[1]#ComboBox_ZipLevel', 'Height=Auto', 'MinHeight=28', 'Width=130'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[7]/TextBlock[1]', 'Height=Auto', 'MinHeight=28', 'MinWidth=70'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[8]/TextBlock[1]#AlgorithmLabel', 'Height=Auto', 'MinHeight=28', 'MinWidth=70'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[2]#TabZP_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[8]/ComboBox[1]#ComboBox_Algorithm', 'Height=Auto', 'MinHeight=28', 'Width=130'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[3]#TabUZ_SidePanel/ScrollViewer[1]/StackPanel[1]', 'Margin=6,2,6,5'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[3]#TabUZ_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[1]/TextBlock[1]#UnZipPasswordLabel', 'Height=Auto', 'MinHeight=28', 'MinWidth=70'),
        ('/Window[1]#Auto7z/Border[1]#WindowBorder/Grid[1]#RootGrid/{clr-namespace:Auto7z_WPF}SettingsPanel[1]#SidePanel/Grid[1]/TabControl[1]/TabItem[3]#TabUZ_SidePanel/ScrollViewer[1]/StackPanel[1]/WrapPanel[1]/TextBox[1]#UnZipPasswordInput', 'Height=Auto', 'MinHeight=28', 'Width=130'),
    ),
    'Views/MessageWindow.xaml': (
        ('/Window[1]', 'MaxHeight=420', 'MinHeight=150', 'Width=300'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid', 'Margin=9'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[1]', 'Height=Auto'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[2]', 'Height=*'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[3]', 'Height=Auto'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#CloseButton', 'Height=26', 'Width=26'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#CloseButton/Path[1]', 'HorizontalAlignment=Center', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#MinimizeButton', 'Height=26', 'Margin=5,0', 'Width=26'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#MinimizeButton/Path[1]', 'HorizontalAlignment=Center', 'Margin=0,0,0,2', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/TextBlock[1]#MessageTitle', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]', 'Margin=0,3,0,5', 'Padding=0,2'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/ScrollViewer[1]', 'Padding=12,0'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/ScrollViewer[1]/TextBlock[1]#QuestionText', 'Height=Auto', 'MinHeight=28', 'Padding=0,6', 'TextAlignment=Center'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[1]', 'Width=*'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[2]', 'Width=8'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[3]', 'Width=*'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Button[1]#ConfirmButton', 'Height=Auto', 'MinHeight=28', 'MinWidth=96'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Button[2]#CancelButton', 'Height=Auto', 'HorizontalAlignment=Right', 'MinHeight=28', 'MinWidth=96'),
    ),
    'Views/PasswordWindow.xaml': (
        ('/Window[1]', 'MaxHeight=300', 'MinHeight=150', 'Width=300'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid', 'Margin=9'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[1]', 'Height=Auto'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[2]', 'Height=*'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[3]', 'Height=Auto'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#CloseButton', 'Height=26', 'Width=26'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#CloseButton/Path[1]', 'HorizontalAlignment=Center', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#MinimizeButton', 'Height=26', 'Margin=5,0', 'Width=26'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#MinimizeButton/Path[1]', 'HorizontalAlignment=Center', 'Margin=0,0,0,2', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/TextBlock[1]#PasswordTitle', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]', 'Margin=0,3,0,5', 'Padding=0,2'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[1]', 'Height=*'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[2]', 'Height=Auto'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/ScrollViewer[1]', 'Padding=12,0,12,4'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/ScrollViewer[1]/TextBlock[1]#PromptText', 'Height=Auto', 'MinHeight=28', 'Padding=0,6', 'TextAlignment=Center'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/TextBox[1]#PasswordInput', 'Height=Auto', 'Margin=7,0', 'MinHeight=28'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[1]', 'Width=*'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[2]', 'Width=8'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[3]', 'Width=*'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Button[1]#ConfirmButton', 'Height=Auto', 'HorizontalAlignment=Left', 'MinHeight=28', 'MinWidth=96'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid[1]/Button[2]#CancelButton', 'Height=Auto', 'HorizontalAlignment=Right', 'MinHeight=28', 'MinWidth=96'),
    ),
    'Views/ProcessWindow.xaml': (
        ('/Window[1]', 'MaxHeight=300', 'MinHeight=150', 'Width=300'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid', 'Margin=9'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[1]', 'Height=Auto'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[2]', 'Height=*'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Grid.RowDefinitions[1]/RowDefinition[3]', 'Height=Auto'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#CloseButton', 'Height=26', 'Width=26'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[1]#CloseButton/Path[1]', 'HorizontalAlignment=Center', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#MinimizeButton', 'Height=26', 'Margin=5,0', 'Width=26'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/{clr-namespace:Auto7z_WPF}CaptionButton[2]#MinimizeButton/Path[1]', 'HorizontalAlignment=Center', 'Margin=0,0,0,2', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/DockPanel[1]/TextBlock[1]#ProgressTitle', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]', 'Margin=0,3,0,5', 'Padding=0,2,0,10'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[1]', 'Height=*'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[2]', 'Height=Auto'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/ScrollViewer[1]', 'Margin=10,0'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/ScrollViewer[1]/TextBlock[1]#PromptText', 'Height=Auto', 'HorizontalAlignment=Center', 'MinHeight=28', 'Padding=0,6', 'TextAlignment=Left'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Border[1]/Grid[1]/ProgressBar[1]#ProcessBar', 'Height=6', 'Margin=10,0'),
        ('/Window[1]/Border[1]#WindowBorder/Grid[1]#MainGrid/Button[1]#CancelButton', 'Height=Auto', 'HorizontalAlignment=Center', 'MinHeight=28', 'MinWidth=96'),
    ),
    'Views/ThemeColorPicker.xaml': (
        ('/Window[1]', 'FontSize=13', 'MinHeight=320', 'Width=324'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[1]', 'Height=Auto', 'MinHeight=54'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[2]', 'Height=1'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[3]', 'Height=167'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[4]', 'Height=Auto'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid.RowDefinitions[1]/RowDefinition[5]', 'Height=*'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[1]', 'Width=Auto'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[2]', 'Width=*'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid[1]/Grid.ColumnDefinitions[1]/ColumnDefinition[3]', 'Width=Auto'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid[1]/Button[1]#CancelButton', 'Height=Auto', 'HorizontalAlignment=Left', 'Margin=12,0,0,0', 'MaxWidth=100', 'MinHeight=28', 'MinWidth=60', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid[1]/TextBlock[1]', 'FontSize=15', 'Height=Auto', 'Margin=6,0', 'MinHeight=28', 'Padding=0,4', 'TextAlignment=Center', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Grid[1]/Button[2]#ApplyButton', 'Height=Auto', 'HorizontalAlignment=Right', 'Margin=0,0,12,0', 'MaxWidth=100', 'MinHeight=28', 'MinWidth=60', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Border[2]#Plane', 'Height=147', 'Margin=0,4,0,0'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Border[2]#Plane/Grid[1]', 'Margin=2'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Border[2]#Plane/Grid[1]/Canvas[1]#PlaneTrack/Grid[1]#Target', 'Height=18', 'Width=18'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Border[2]#Plane/Grid[1]/Canvas[1]#PlaneTrack/Grid[1]#Target/Ellipse[2]', 'Margin=1'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Border[3]#Hue', 'Height=23'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Border[3]#Hue/Grid[1]', 'Margin=2,0'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Border[3]#Hue/Grid[1]/Border[1]', 'Height=12'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Border[3]#Hue/Grid[1]/Canvas[1]#HueTrack/Grid[1]#HueTarget', 'Height=19', 'Width=19'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/Border[3]#Hue/Grid[1]/Canvas[1]#HueTrack/Grid[1]#HueTarget/Ellipse[2]', 'Margin=1'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]', 'VerticalAlignment=Center', 'Width=288'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]', 'MinHeight=48'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/StackPanel[1]', 'HorizontalAlignment=Left', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/StackPanel[1]/StackPanel[1]', 'Width=54'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/StackPanel[1]/StackPanel[1]/Ellipse[1]', 'Height=25', 'Width=25'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/StackPanel[1]/StackPanel[1]/TextBlock[1]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/StackPanel[1]/Path[1]', 'Margin=2,8'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/StackPanel[1]/StackPanel[2]', 'Width=54'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/StackPanel[1]/StackPanel[2]/Ellipse[1]', 'Height=25', 'Width=25'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/StackPanel[1]/StackPanel[2]/TextBlock[1]', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/Border[1]#Field', 'HorizontalAlignment=Right', 'MinHeight=36', 'VerticalAlignment=Center', 'Width=152'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/Border[1]#Field/DockPanel[1]', 'Margin=9,0,7,0'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/Border[1]#Field/DockPanel[1]/TextBlock[1]', 'FontSize=12', 'Height=Auto', 'MaxWidth=56', 'MinHeight=28', 'Padding=0,6', 'VerticalAlignment=Center'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/Border[1]#Field/DockPanel[1]/Border[1]', 'Margin=9,7,6,7', 'Width=1'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/Grid[1]/Border[1]#Field/DockPanel[1]/TextBox[1]#Hex', 'FontSize=15', 'Height=Auto', 'MinHeight=28'),
        ('/Window[1]/Border[1]#PickerFrame/Grid[1]/StackPanel[1]/TextBlock[1]#ErrorMessage', 'FontSize=12', 'Height=Auto', 'MinHeight=28', 'TextAlignment=Center'),
    ),
}

# XAML 里内联十六进制色值的基线数量（2026-12-27：共享调色板 18 处，取色器渐变 7 处）。
# 界面配色若被批量改动，这个数会变 —— 让改动者显式更新，从而留下痕迹。
BASELINE_XAML_COLORS = 25

problems = []


def fail(code, msg):
    problems.append((code, msg))
    print("  !!   " + msg)


def ok(msg):
    print("  OK   " + msg)


def walk(exts, exclude=("obj", "objgui", "objwatchdog", "bin", "publish", ".git")):
    out = []
    for root, dirs, files in os.walk(SRC):
        dirs[:] = [d for d in dirs if d not in exclude]
        for n in files:
            if n.endswith(exts):
                out.append(os.path.join(root, n))
    return out


print("=" * 74)
print("外观约束：颜色集中定义 / 布局未漂移 / 窗口结构完整")
print("=" * 74)

# ---------------------------------------------------------------- A 颜色集中
print("\n【A】颜色不在窗口里硬编码")
HEX = re.compile(r"#[0-9A-Fa-f]{6}\b")
RGB = re.compile(r"Color\.FromRgb")

# 只认集中定义的调色板、默认色与预设声明，不再豁免整个主窗口。
color_hits = []
for f in walk((".cs",)):
    name = Path(f).relative_to(SRC).as_posix()
    text = io.open(f, encoding="utf-8", errors="replace").read()
    for i, line in enumerate(text.splitlines(), 1):
        s = line.strip()
        if s.startswith("//"):
            continue
        if RGB.search(s) or HEX.search(s):
            if name == 'Views/Theming/Appearance.cs':
                if HEX.search(s) and 'Brush(' in s and not RGB.search(s):
                    continue
                # 解析 HEX、对比度混色与选区着色只换算变量，不允许新增固定 RGB。
                if not HEX.search(s) and (re.search(r'Color\.FromRgb\((?:\(byte\)\(rgb >> 16\)|blend\(source\.R, step\))', s)
                                          or s == 'var selection = highContrast ? accent : Frozen(Color.FromRgb('):
                    continue
            if name == 'Services/AppConfig.cs' and s == 'internal const string DefaultThemeColor = "#1C71D8";':
                continue
            if name == 'Views/MainWindow.Appearance.cs' and s.startswith('private static readonly string[] _themePresets = '):
                continue
            if name == 'ViewModel/ThemeColorPickerViewModel.cs' and not HEX.search(s) and re.search(
                    r'Color\.FromRgb\((?:\(byte\)\(rgb >> 16\)|[vxm], [vxm], [vxm]\))', s):
                continue
            color_hits.append("%s:%d" % (name, i))

if color_hits:
    fail("A", "C# 里颜色硬编码在 %d 处：%s" % (len(color_hits), ", ".join(color_hits[:4])))
else:
    ok("未发现调色、默认色和预设以外的 C# 颜色硬编码")

# XAML 内联色值单独统计，作为「界面配色未被批量改动」的守卫
xaml_colors = 0
for f in walk((".xaml",)):
    if os.path.basename(f) in ("en-US.xaml", "zh-CN.xaml", "zh-TW.xaml"):
        continue
    text = io.open(f, encoding="utf-8", errors="replace").read()
    xaml_colors += len(HEX.findall(text))
if xaml_colors != BASELINE_XAML_COLORS:
    fail("A", "XAML 内联色值 %d 个，基线 %d —— 配色可能被改动"
         % (xaml_colors, BASELINE_XAML_COLORS))
else:
    ok("XAML 内联色值 %d 个，与基线一致" % xaml_colors)

views = Path(SRC) / 'Views'
mw, palette = views / 'MainWindow.xaml.cs', views / 'Theming' / 'Appearance.cs'
if not (mw.is_file() and palette.is_file() and check_result_colors(
        mw.read_text(encoding='utf-8-sig'), palette.read_text(encoding='utf-8-sig'))):
    fail("A", "三态分派或原始颜色映射不符合约定")

# ---------------------------------------------------------------- B 布局未漂移
LAYOUT_ATTRS = {
    'Width', 'Height', 'Margin', 'Padding', 'FontSize', 'MinWidth', 'MaxWidth',
    'MinHeight', 'MaxHeight', 'HorizontalAlignment', 'VerticalAlignment', 'TextAlignment',
}
XAML_NS = '{http://schemas.microsoft.com/winfx/2006/xaml}'
WPF_NS = '{http://schemas.microsoft.com/winfx/2006/xaml/presentation}'


def layout_rows(node, parent='', index=1):
    """用同类型兄弟序号区分匿名控件；命名控件与模板同时记录名称或资源键。"""
    tag = node.tag.removeprefix(WPF_NS)
    name = node.get(XAML_NS + 'Name') or node.get('Name') or node.get(XAML_NS + 'Key')
    control = f'{parent}/{tag}[{index}]' + (f'#{name}' if name else '')
    attrs = sorted(f'{k}={v}' for k, v in node.items() if k in LAYOUT_ATTRS)
    if attrs:
        yield (control, *attrs)
    seen = Counter()
    for child in node:
        seen[child.tag] += 1
        yield from layout_rows(child, control, seen[child.tag])


def layout_counts(rows):
    return Counter((path, control, attr) for path, items in rows.items()
                   for control, *attrs in items for attr in attrs)


def check_layout():
    expected = layout_counts(BASELINE_LAYOUT)
    actual = Counter()
    per_file = {}
    for f in walk(('.xaml',)):
        path = Path(f).relative_to(SRC).as_posix()
        if path in ('Resources/Languages/en-US.xaml', 'Resources/Languages/zh-CN.xaml',
                    'Resources/Languages/zh-TW.xaml'):
            continue
        try:
            root = ET.parse(f).getroot()
        except (ET.ParseError, OSError) as exc:
            fail('B', f'{path} 无法解析布局：{exc}')
            return
        counts = layout_counts({path: layout_rows(root)})
        if counts:
            actual.update(counts)
            per_file[path] = sum(counts.values())

    total = sum(actual.values())
    kinds = len({attr for _, _, attr in actual})
    if total != BASELINE_LAYOUT_ATTRS:
        fail('B', f'布局属性总数 {total}，基线 {BASELINE_LAYOUT_ATTRS}（差 {total - BASELINE_LAYOUT_ATTRS:+d}）')
    if actual != expected:
        # 双向按次数做差。仅截断输出，不截断比较范围。
        for label, delta in (('缺少', expected - actual), ('新增', actual - expected)):
            if delta:
                sample = '; '.join(f'{path} {control} {attr} ×{delta[path, control, attr]}'
                                   for path, control, attr in sorted(delta)[:3])
                fail('B', f'布局属性{label} {sum(delta.values())} 处：{sample}')
    elif total == BASELINE_LAYOUT_ATTRS:
        details = ', '.join(f'{path}={n}' for path, n in sorted(per_file.items()))
        ok(f'布局属性 {total} 处、{kinds} 种取值，逐文件、控件和属性计次与基线一致（{details}）')


print("\n【B】XAML 布局属性未漂移")
check_layout()

# ---------------------------------------------------------------- C 窗口结构
print("\n【C】窗口结构与字符串键")
lang_dir = os.path.join(SRC, "Resources", "Languages")
keysets = {}
for ln in ("zh-CN", "zh-TW", "en-US"):
    f = os.path.join(lang_dir, ln + ".xaml")
    if not os.path.isfile(f):
        fail("C", "缺少语言文件 %s.xaml" % ln)
        continue
    text = io.open(f, encoding="utf-8", errors="replace").read()
    keysets[ln] = set(re.findall(r'x:Key="([^"]+)"', text))

if len(keysets) == 3:
    base = keysets["zh-CN"]
    bad = []
    for ln, ks in keysets.items():
        only = ks - base
        miss = base - ks
        if only:
            bad.append("%s 多 %d 个" % (ln, len(only)))
        if miss:
            bad.append("%s 缺 %d 个" % (ln, len(miss)))
    if bad:
        fail("C", "三语键不一致：" + "; ".join(bad))
    else:
        ok("三语键完全一致（各 %d 个）" % len(base))

# 每个 .xaml 的 x:Class 必须在代码里存在同名类
classes = set()
for f in walk((".cs",)):
    text = io.open(f, encoding="utf-8", errors="replace").read()
    for m in re.finditer(r"partial\s+class\s+(\w+)", text):
        classes.add(m.group(1))

orphan = []
for f in walk((".xaml",)):
    name = os.path.basename(f)
    text = io.open(f, encoding="utf-8", errors="replace").read()
    m = re.search(r'x:Class="[\w\.]*\.(\w+)"', text)
    if m and m.group(1) not in classes:
        orphan.append("%s -> %s" % (name, m.group(1)))

if orphan:
    fail("C", "XAML 的 x:Class 找不到对应类：" + ", ".join(orphan))
else:
    ok("所有 x:Class 都有对应的 partial class")

# ---------------------------------------------------------------- 汇总
print("\n" + "=" * 74)
if problems:
    print("发现 %d 项外观约束违规：" % len(problems))
    for c, m in problems:
        print("  [%s] %s" % (c, m))
    print("FAIL")
    sys.exit(1)

print("颜色集中定义、布局未漂移、窗口结构完整")
print("PASS")
sys.exit(0)
