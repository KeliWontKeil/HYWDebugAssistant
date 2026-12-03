using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace HYWDebugAssistant.Ui.Input;

/// <summary>
/// **"用户正在打字"的判定**：焦点在文本输入类控件上时，手势与快捷键都必须让路。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>为什么单独一处</b>：快捷键层与"按住某键"的手势层都要问同一个问题。两处各写一份
///     就会出现"按 W 弹了思索窗，同时输入框里少了几个字母"这类只在特定焦点下复现的缺陷；</item>
///   <item><b>为什么向上找祖先</b>：事件源常常是输入控件模板内部的元素（<c>TextPresenter</c> /
///     <c>ScrollViewer</c>），只看源类型会漏；</item>
///   <item>只认**文本输入**：按钮、列表这类"有焦点"的控件不算 —— 它们在焦点上时按键仍该是手势。</item>
/// </list>
/// </remarks>
public static class TextEntryFocus
{
    /// <summary>该事件源是否属于一个文本输入控件。</summary>
    /// <param name="source">事件源（通常是获得焦点的控件）。</param>
    /// <returns>是文本输入 ⇒ 调用方让路。</returns>
    public static bool Is(object? source)
    {
        if (source is TextBox or NumericUpDown or AutoCompleteBox)
        {
            return true;
        }

        return source is Visual visual
            && visual.GetVisualAncestors().Any(ancestor => ancestor is TextBox or NumericUpDown or AutoCompleteBox);
    }
}
