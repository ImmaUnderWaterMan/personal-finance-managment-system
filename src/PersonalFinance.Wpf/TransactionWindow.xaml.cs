using System.Windows;
using System.Windows.Controls;
using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Contracts.Validation;

namespace PersonalFinance.Wpf;

public partial class TransactionWindow : Window
{
    private readonly FinanceApi api;
    private readonly CategoryDto[] categories;
    private readonly Guid requestId = Guid.NewGuid();
    private bool saving;

    public TransactionWindow(FinanceApi api, AccountDto[] accounts, CategoryDto[] categories)
    {
        this.api = api;
        this.categories = categories;
        InitializeComponent();
        AccountBox.DisplayMemberPath = "Name";
        AccountBox.ItemsSource = accounts;
        AccountBox.SelectedIndex = 0;
        CategoryBox.DisplayMemberPath = "Name";
        DateBox.DisplayDateStart = FinanceValidation.MinOperationDate.ToDateTime(TimeOnly.MinValue);
        DateBox.SelectedDate = FinanceValidation.Today().ToDateTime(TimeOnly.MinValue);
        UpdateCategories();
        Loaded += (_, _) => AmountBox.Focus();
    }

    private void TypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CategoryBox is not null && categories is not null) UpdateCategories();
    }

    private void UpdateCategories()
    {
        CategoryBox.ItemsSource = categories.Where(c => c.Type == (TypeBox.SelectedIndex == 1 ? TransactionType.Income : TransactionType.Expense)).ToArray();
        CategoryBox.SelectedIndex = 0;
    }

    private async void Save(object sender, RoutedEventArgs e)
    {
        if (saving) return;
        if (!FinanceValidation.TryParseMoney(AmountBox.Text, out var amount) || !FinanceValidation.IsValidPositiveAmount(amount))
        { ErrorLabel.Text = FinanceValidation.AmountError; return; }
        if (DateBox.SelectedDate is not DateTime date ||
            !FinanceValidation.IsValidOperationDate(DateOnly.FromDateTime(date), FinanceValidation.Today()))
        { ErrorLabel.Text = FinanceValidation.OperationDateError; return; }
        if (!FinanceValidation.IsValidComment(DescriptionBox.Text))
        { ErrorLabel.Text = FinanceValidation.CommentError; return; }
        if (AccountBox.SelectedItem is not AccountDto account || CategoryBox.SelectedItem is not CategoryDto category)
        { ErrorLabel.Text = "Выберите счёт и категорию."; return; }
        var button = (Button)sender;
        saving = true; button.IsEnabled = false;
        try
        {
            var request = new CreateTransactionRequest(requestId, account.Id, category.Id, category.Type, amount, DateOnly.FromDateTime(date), string.IsNullOrWhiteSpace(DescriptionBox.Text) ? null : DescriptionBox.Text.Trim());
            await api.SendAsync<TransactionDto>("transactions", request);
            DialogResult = true;
        }
        catch (Exception exception) when (exception is System.Net.Http.HttpRequestException or TaskCanceledException or InvalidOperationException)
        { ErrorLabel.Text = exception is System.Net.Http.HttpRequestException ? "Сервер недоступен. Попробуйте ещё раз." : exception.Message; }
        finally { saving = false; button.IsEnabled = true; }
    }
}
