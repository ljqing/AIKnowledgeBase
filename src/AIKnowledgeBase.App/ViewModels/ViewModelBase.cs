namespace AIKnowledgeBase.App.ViewModels;

using AIKnowledgeBase.Core;
using CommunityToolkit.Mvvm.ComponentModel;

public abstract class ViewModelBase : ObservableObject
{
    protected ViewModelBase()
    {
        Texts.CultureChanged += OnLanguageChangedCore;
    }

    /// <summary>语言切换后让所有绑定属性重新求值，包括由 Texts.Get 计算的摘要与占位文案。</summary>
    private void OnLanguageChangedCore()
    {
        OnPropertyChanged((string?)null);
        OnLanguageChanged();
    }

    /// <summary>
    /// 子类重写以修正在字段里缓存了文案的内容（如「共 N 个文档」这类页面状态行）。
    /// 只重算已有数据，不要借此重新查库。
    /// </summary>
    protected virtual void OnLanguageChanged()
    {
    }
}
