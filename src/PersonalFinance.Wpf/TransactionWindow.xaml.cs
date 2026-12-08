using System.Globalization;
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
    private readonly TransactionSubmission submission;
    private bool saving;

    public TransactionWindow(FinanceApi api, AccountDto[] accounts, CategoryDto[] categories, TransactionSubmission? submission = null)
    {
        this.api = api;
        this.submission = submission ?? new TransactionSubmission(api);
        var pending = this.submission.PendingRequest;
        this.categories = pending is not null && categories.All(c => c.Id != pending.CategoryId)
            ? categories.Append(new(pending.CategoryId, "Категория недоступна", pending.Type)).ToArray() : categories;
        if (pending is not null && accounts.All(a => a.Id != pending.AccountId))
            accounts = accounts.Append(new(pending.AccountId, "Счёт недоступен", 0, true)).ToArray();
        InitializeComponent();
        AccountBox.DisplayMemberPath = "Name";
        AccountBox.SelectedValuePath = "Id";
        AccountBox.ItemsSource = accounts;
        AccountBox.SelectedIndex = 0;
        CategoryBox.DisplayMemberPath = "Name";
        CategoryBox.SelectedValuePath = "Id";
        DateBox.DisplayDateStart = FinanceValidation.MinOperationDate.ToDateTime(TimeOnly.MinValue);
        DateBox.SelectedDate = FinanceValidation.Today().ToDateTime(TimeOnly.MinValue);
        UpdateCategories();
        if (pending is not null)
        {
            TypeBox.SelectedIndex = pending.Type == TransactionType.Income ? 1 : 0;
            UpdateCategories();
            AccountBox.SelectedValue = pending.AccountId;
            CategoryBox.SelectedValue = pending.CategoryId;
            AmountBox.Text = pending.Amount.ToString(CultureInfo.InvariantCulture);
            DateBox.SelectedDate = pending.OperationDate.ToDateTime(TimeOnly.MinValue);
            DescriptionBox.Text = pending.Comment ?? "";
            ErrorLabel.Text = "Результат предыдущей отправки не подтверждён. Повторите ту же операцию.";
        }
        api.SessionExpired += SessionChanged;
        api.AuthenticationRestored += SessionChanged;
        Closing += (_, args) => args.Cancel = saving;
        Closed += (_, _) => { api.SessionExpired -= SessionChanged; api.AuthenticationRestored -= SessionChanged; };
        Loaded += (_, _) => AmountBox.Focus();
        UpdateInputState();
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
        var request = submission.PendingRequest;
        if (request is null)
        {
            if (!FinanceValidation.TryParseMoney(AmountBox.Text, out var amount) || !FinanceValidation.IsValidPositiveAmount(amount))
            { ErrorLabel.Text = FinanceValidation.AmountError; return; }
            if (DateBox.SelectedDate is not DateTime date ||
                !FinanceValidation.IsValidOperationDate(DateOnly.FromDateTime(date), FinanceValidation.Today()))
            { ErrorLabel.Text = FinanceValidation.OperationDateError; return; }
            if (!FinanceValidation.IsValidComment(DescriptionBox.Text))
            { ErrorLabel.Text = FinanceValidation.CommentError; return; }
            if (AccountBox.SelectedItem is not AccountDto account || CategoryBox.SelectedItem is not CategoryDto category)
            { ErrorLabel.Text = "Выберите счёт и категорию."; return; }
            request = new(Guid.Empty, account.Id, category.Id, category.Type, amount, DateOnly.FromDateTime(date),
                string.IsNullOrWhiteSpace(DescriptionBox.Text) ? null : DescriptionBox.Text.Trim());
        }
        saving = true;
        var saved = false;
        UpdateInputState();
        try
        {
            await submission.SubmitAsync(request);
            saved = true;
        }
        catch (Exception exception) when (exception is System.Net.Http.HttpRequestException or TaskCanceledException or InvalidOperationException)
        { ErrorLabel.Text = exception.Message; }
        finally { saving = false; UpdateInputState(); }
        if (saved) DialogResult = true;
    }

    private void UpdateInputState()
    {
        var editable = !saving && !submission.HasUncertainOutcome;
        TypeBox.IsEnabled = AmountBox.IsEnabled = AccountBox.IsEnabled = CategoryBox.IsEnabled =
            DateBox.IsEnabled = DescriptionBox.IsEnabled = editable;
        SaveButton.IsEnabled = !saving;
        SaveButton.Content = submission.HasUncertainOutcome ? "Повторить" : "Добавить";
        SignInAgainButton.IsEnabled = !saving;
        SignInAgainButton.Visibility = api.IsSessionExpired || submission.RequiresOriginalUser ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SessionChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(UpdateInputState);

    private void SignInAgain(object sender, RoutedEventArgs e)
    {
        if (saving) return;
        if (new LoginWindow(api) { Owner = this }.ShowDialog() == true)
            ErrorLabel.Text = submission.RequiresOriginalUser
                ? "Войдите под той же учётной записью, с которой отправлялась операция."
                : "Вход выполнен. Повторите отправку операции.";
        UpdateInputState();
    }
}
