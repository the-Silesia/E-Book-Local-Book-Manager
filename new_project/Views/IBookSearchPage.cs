namespace new_project.Views;

//由主窗口搜索框调用，使具体页面自行决定如何筛选内容。
public interface IBookSearchPage
{
    //接收最新查询；传入 null 或空字符串表示清除搜索。
    void SetBookSearchQuery(string? query);
}
