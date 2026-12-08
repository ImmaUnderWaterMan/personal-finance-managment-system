using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PersonalFinance.Contracts.Accounts;
using PersonalFinance.Contracts.Budgets;
using PersonalFinance.Contracts.Reports;
using PersonalFinance.Contracts.Transactions;
using PersonalFinance.Contracts.Validation;

namespace PersonalFinance.Wpf;

public partial class MainWindow : Window
{
    private readonly FinanceApi api;
    private readonly Dictionary<Guid, TransactionSubmission> pendingSubmissions = [];
    private readonly List<FinanceTransaction> transactions = [];
    private readonly List<FinanceTransaction> periodTransactions = [];
    private AccountDto[] accounts = [];
    private CategoryDto[] categories = [];
    private FinanceReportDto? monthlyReport;
    private FinanceReportDto? periodReport;
    private BudgetReportDto[] currentMonthBudgets = [];
    private BudgetReportDto[] selectedMonthBudgets = [];
    private int budgetYear;
    private int budgetMonth;
    private DateOnly reportFrom;
    private DateOnly reportToExclusive;
    private DateOnly? historyFrom;
    private DateOnly? historyToExclusive;
    private string page = "Обзор";
    private TransactionPageDto? historyPage;
    private int historyPageNumber = 1;
    private const int HistoryPageSize = 25;
    private CancellationTokenSource? searchDelay;
    private bool loading;
    private bool savingAccount;

    public MainWindow(FinanceApi api)
    {
        this.api = api;
        InitializeComponent();
        var today = FinanceValidation.Today();
        budgetYear = today.Year;
        budgetMonth = today.Month;
        var culture = CultureInfo.GetCultureInfo("ru-RU");
        BudgetMonthBox.ItemsSource = Enumerable.Range(1, 12)
            .Select(month => new Choice(culture.TextInfo.ToTitleCase(culture.DateTimeFormat.GetMonthName(month)), month))
            .ToArray();
        BudgetMonthBox.SelectedValue = budgetMonth;
        BudgetYearBox.Text = budgetYear.ToString(CultureInfo.InvariantCulture);
        reportFrom = new DateOnly(today.Year, today.Month, 1);
        reportToExclusive = reportFrom.AddMonths(1);
        ReportFromDate.SelectedDate = reportFrom.ToDateTime(TimeOnly.MinValue);
        ReportToDate.SelectedDate = reportToExclusive.AddDays(-1).ToDateTime(TimeOnly.MinValue);
        Loaded += async (_, _) => await Reload();
        api.SessionExpired += SessionChanged;
        api.AuthenticationRestored += SessionChanged;
        Closed += (_, _) => { searchDelay?.Cancel(); api.SessionExpired -= SessionChanged; api.AuthenticationRestored -= SessionChanged; };
    }

    internal static string Money(decimal amount) => amount.ToString("N2", CultureInfo.GetCultureInfo("ru-RU")) + " ₽";

    private async Task Reload()
    {
        if (loading) return;
        searchDelay?.Cancel();
        SetLoading(true);
        try
        {
            var today = FinanceValidation.Today();
            var from = new DateOnly(today.Year, today.Month, 1);
            var to = from.AddMonths(1);
            var loadedAccounts = await api.GetAsync<AccountDto[]>("accounts");
            var loadedCategories = await api.GetAsync<CategoryDto[]>("categories");
            var report = await GetReport(from, to);
            var selectedReport = reportFrom == from && reportToExclusive == to
                ? report
                : await GetReport(reportFrom, reportToExclusive);
            var history = await GetTransactionHistory(null, null, 1, 5);
            var selectedHistory = await GetTransactionHistory(historyFrom, historyToExclusive, historyPageNumber, HistoryPageSize);
            var budgets = await GetBudgets(today.Year, today.Month);
            var selectedBudgets = budgetYear == today.Year && budgetMonth == today.Month
                ? budgets
                : await GetBudgets(budgetYear, budgetMonth);
            accounts = loadedAccounts;
            categories = loadedCategories;
            monthlyReport = report;
            periodReport = selectedReport;
            currentMonthBudgets = budgets;
            selectedMonthBudgets = selectedBudgets;
            transactions.Clear();
            transactions.AddRange(MapTransactions(history.Items));
            periodTransactions.Clear();
            periodTransactions.AddRange(MapTransactions(selectedHistory.Items));
            historyPage = selectedHistory;
            historyPageNumber = selectedHistory.Page;
            AccountsList.ItemsSource = report.Accounts.Select(a => new
            {
                a.AccountId,
                a.Name,
                BalanceText = Money(a.BalanceAtEnd),
                StateText = a.IsArchived ? "Архивный счёт · RUB" : "Активный счёт · RUB",
                CanArchive = !a.IsArchived
            }).ToArray();
            BudgetGauge.Value = FinanceMath.Percentage(budgets.Sum(b => (double)b.Budget.Spent), budgets.Sum(b => (double)b.Budget.Limit));
            UpdatePage();
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            MessageBox.Show(this, exception is HttpRequestException ? "Сервер недоступен. Проверьте запуск PersonalFinance.Api." : exception.Message, "Не удалось загрузить данные", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetLoading(false);
        }
    }

    private void SetLoading(bool value)
    {
        loading = value;
        ReportPeriodControls.IsEnabled = !value;
        BudgetPeriodControls.IsEnabled = !value;
        HistoryPeriodControls.IsEnabled = !value;
        SearchBox.IsEnabled = !value;
        foreach (var button in new[] { OverviewNav, AccountsNav, TransactionsNav, BudgetsNav, ReportsNav }) button.IsEnabled = !value;
        UpdateHistoryPager();
    }

    private Task<FinanceReportDto> GetReport(DateOnly from, DateOnly toExclusive) =>
        api.GetAsync<FinanceReportDto>(FormattableString.Invariant(
            $"reports/summary?from={from:yyyy-MM-dd}&toExclusive={toExclusive:yyyy-MM-dd}"));

    private async void ApplyReportPeriod(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount) return;
        ReportPeriodError.Visibility = Visibility.Collapsed;

        if (ReportFromDate.SelectedDate is not DateTime fromDate || ReportToDate.SelectedDate is not DateTime toDate)
        {
            ShowReportError("Выберите дату начала и дату окончания периода.");
            return;
        }

        var from = DateOnly.FromDateTime(fromDate);
        var through = DateOnly.FromDateTime(toDate);
        if (from > through)
        {
            ShowReportError("Дата начала не должна быть позже даты окончания.");
            return;
        }
        if (through == DateOnly.MaxValue)
        {
            ShowReportError("Выберите более раннюю дату окончания.");
            return;
        }

        var toExclusive = through.AddDays(1);
        SetLoading(true);
        try
        {
            var report = await GetReport(from, toExclusive);
            reportFrom = from;
            reportToExclusive = toExclusive;
            periodReport = report;
            if (page == "Отчёты") ShowSummary(report, true);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            ShowReportError(exception is HttpRequestException
                ? "Сервер недоступен. Проверьте запуск PersonalFinance.Api."
                : exception is TaskCanceledException
                    ? "Сервер не ответил вовремя. Попробуйте ещё раз."
                    : exception.Message);
        }
        finally
        {
            SetLoading(false);
        }
    }

    private void ShowReportError(string message)
    {
        ReportPeriodError.Text = message;
        ReportPeriodError.Visibility = Visibility.Visible;
    }

    private void ShowSummary(FinanceReportDto report, bool selectedPeriod)
    {
        PeriodLabel.Text = selectedPeriod
            ? $"{report.From:dd.MM.yyyy} — {report.ToExclusive.AddDays(-1):dd.MM.yyyy}"
            : report.From.ToDateTime(TimeOnly.MinValue).ToString("MMMM yyyy", CultureInfo.GetCultureInfo("ru-RU"));
        BalanceTitle.Text = selectedPeriod ? "Баланс на конец периода" : "Общий баланс";
        IncomeTitle.Text = selectedPeriod ? "Доходы за период" : "Доходы за месяц";
        ExpenseTitle.Text = selectedPeriod ? "Расходы за период" : "Расходы за месяц";
        BalanceLabel.Text = Money(report.Accounts.Sum(a => a.BalanceAtEnd));
        IncomeLabel.Text = Money(report.TotalIncome);
        ExpenseLabel.Text = Money(report.TotalExpense);
        ReportList.ItemsSource = report.ExpensesByCategory.Select(c => new { Category = c.Name, AmountText = Money(c.Amount) }).ToArray();
        ReportTotal.Text = "Разница доходов и расходов за период: " + Money(report.NetIncome);
        ReportEmptyLabel.Visibility = report.ExpensesByCategory.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SavingsGauge.Value = Math.Clamp(FinanceMath.Percentage(report.NetIncome, report.TotalIncome), 0d, 100d);
        var maximum = report.ExpensesByCategory.Count > 0 ? report.ExpensesByCategory.Max(c => c.Amount) : 1m;
        ChartList.ItemsSource = report.ExpensesByCategory.Select((c, i) => new
        {
            Category = c.Name,
            AmountText = Money(c.Amount),
            Height = FinanceMath.Percentage(c.Amount, maximum) / 100d * 115d,
            Color = i == 0 ? "#805EFF" : "#A0AFDA"
        }).ToArray();
    }

    private async void Navigate(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount) return;
        page = (string)((Button)sender).Tag;
        UpdatePage();
        if (page is "Обзор" or "Операции")
            await RefreshOperations(1, historyFrom, historyToExclusive, page == "Обзор");
    }

    private void UpdatePage()
    {
        PageTitle.Text = page;
        InsightsPanel.Visibility = page is "Обзор" or "Отчёты" ? Visibility.Visible : Visibility.Collapsed;
        SummaryPanel.Visibility = page is "Обзор" or "Отчёты" ? Visibility.Visible : Visibility.Collapsed;
        AccountsPanel.Visibility = page is "Обзор" or "Счета" ? Visibility.Visible : Visibility.Collapsed;
        OperationsPanel.Visibility = page is "Обзор" or "Операции" ? Visibility.Visible : Visibility.Collapsed;
        BudgetsPanel.Visibility = page is "Обзор" or "Бюджеты" ? Visibility.Visible : Visibility.Collapsed;
        ReportsPanel.Visibility = page == "Отчёты" ? Visibility.Visible : Visibility.Collapsed;
        ReportPeriodPanel.Visibility = page == "Отчёты" ? Visibility.Visible : Visibility.Collapsed;
        BudgetIndicator.Visibility = page == "Отчёты" ? Visibility.Collapsed : Visibility.Visible;
        RhythmIndicators.Columns = page == "Отчёты" ? 1 : 2;
        var report = page == "Отчёты" ? periodReport : monthlyReport;
        if (report is not null) ShowSummary(report, page == "Отчёты");
        BudgetPeriodPanel.Visibility = page == "Бюджеты" ? Visibility.Visible : Visibility.Collapsed;
        var currentMonth = monthlyReport?.From ?? FinanceValidation.Today();
        if (page == "Бюджеты")
        {
            ShowBudgets(selectedMonthBudgets, budgetYear, budgetMonth);
            PeriodLabel.Text = BudgetPeriodText(budgetYear, budgetMonth);
        }
        else
        {
            ShowBudgets(currentMonthBudgets, currentMonth.Year, currentMonth.Month);
        }
        HistoryPeriodPanel.Visibility = page == "Операции" ? Visibility.Visible : Visibility.Collapsed;
        OperationsTitle.Text = page == "Операции" ? "История операций" : "Последние операции";
        if (page == "Операции")
        {
            PeriodLabel.Text = historyFrom is DateOnly from && historyToExclusive is DateOnly to
                ? $"{from:dd.MM.yyyy} — {to.AddDays(-1):dd.MM.yyyy}"
                : "Вся история";
        }
        ShowTransactions();
        foreach (var button in new[] { OverviewNav, AccountsNav, TransactionsNav, BudgetsNav, ReportsNav })
        {
            button.Background = button.Tag.ToString() == page ? new SolidColorBrush(Color.FromRgb(128, 94, 255)) : Brushes.Transparent;
            button.Foreground = button.Tag.ToString() == page ? Brushes.White : new SolidColorBrush(Color.FromRgb(64, 72, 103));
        }
    }

    private async void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (OperationsGrid is null || loading) return;
        searchDelay?.Cancel();
        var delay = new CancellationTokenSource();
        searchDelay = delay;
        try
        {
            await Task.Delay(300, delay.Token);
            await RefreshOperations(1, historyFrom, historyToExclusive, page != "Операции");
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(searchDelay, delay)) searchDelay = null;
            delay.Dispose();
        }
    }

    private void ShowTransactions()
    {
        var source = page == "Операции" ? periodTransactions : transactions;
        OperationsGrid.ItemsSource = source.ToArray();
        EmptyLabel.Visibility = source.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryPager.Visibility = page == "Операции" ? Visibility.Visible : Visibility.Collapsed;
        UpdateHistoryPager();
    }

    private void UpdateHistoryPager()
    {
        HistoryPageLabel.Text = historyPage is null || historyPage.TotalCount == 0
            ? "Операций: 0"
            : $"Страница {historyPage.Page} из {historyPage.TotalPages} · Операций: {historyPage.TotalCount}";
        PreviousHistoryPageButton.IsEnabled = !loading && historyPage is { Page: > 1 };
        NextHistoryPageButton.IsEnabled = !loading && historyPage is not null && historyPage.Page < historyPage.TotalPages;
    }

    private async void PreviousHistoryPage(object sender, RoutedEventArgs e) =>
        await RefreshOperations(historyPageNumber - 1, historyFrom, historyToExclusive);

    private async void NextHistoryPage(object sender, RoutedEventArgs e) =>
        await RefreshOperations(historyPageNumber + 1, historyFrom, historyToExclusive);

    private async Task<TransactionPageDto> GetTransactionHistory(
        DateOnly? from, DateOnly? toExclusive, int pageNumber, int pageSize)
    {
        var query = "transactions?pageSize=" + pageSize.ToString(CultureInfo.InvariantCulture) +
            "&search=" + Uri.EscapeDataString(SearchBox.Text.Trim());
        if (from is DateOnly start) query += FormattableString.Invariant($"&from={start:yyyy-MM-dd}");
        if (toExclusive is DateOnly end) query += FormattableString.Invariant($"&toExclusive={end:yyyy-MM-dd}");
        var result = await api.GetAsync<TransactionPageDto>(query + "&page=" + pageNumber.ToString(CultureInfo.InvariantCulture));
        var lastPage = Math.Max(1, result.TotalPages);
        if (pageNumber > lastPage)
            result = await api.GetAsync<TransactionPageDto>(query + "&page=" + lastPage.ToString(CultureInfo.InvariantCulture));
        return result;
    }

    private async Task<bool> RefreshOperations(int pageNumber, DateOnly? from, DateOnly? toExclusive, bool recent = false)
    {
        if (loading || savingAccount || pageNumber < 1) return false;
        SetLoading(true);
        HistoryPeriodError.Visibility = Visibility.Collapsed;
        try
        {
            var result = await GetTransactionHistory(recent ? null : from, recent ? null : toExclusive,
                recent ? 1 : pageNumber, recent ? 5 : HistoryPageSize);
            var target = recent ? transactions : periodTransactions;
            target.Clear();
            target.AddRange(MapTransactions(result.Items));
            if (!recent)
            {
                historyPage = result;
                historyPageNumber = result.Page;
                historyFrom = from;
                historyToExclusive = toExclusive;
            }
            UpdatePage();
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            var message = exception is HttpRequestException ? "Сервер недоступен. Проверьте запуск PersonalFinance.Api."
                : exception is TaskCanceledException ? "Сервер не ответил вовремя. Попробуйте ещё раз." : exception.Message;
            if (recent) MessageBox.Show(this, message, "Не удалось загрузить операции", MessageBoxButton.OK, MessageBoxImage.Warning);
            else ShowHistoryError(message);
            return false;
        }
        finally { SetLoading(false); }
    }

    private IEnumerable<FinanceTransaction> MapTransactions(IEnumerable<TransactionDto> source) =>
        source.Select(t => new FinanceTransaction(t.OperationDate.ToDateTime(TimeOnly.MinValue),
            t.Comment ?? categories.FirstOrDefault(c => c.Id == t.CategoryId)?.Name ?? "Операция",
            categories.FirstOrDefault(c => c.Id == t.CategoryId)?.Name ?? "Категория",
            accounts.FirstOrDefault(a => a.Id == t.AccountId)?.Name ?? "Счёт", t.Amount, t.Type == TransactionType.Income));

    private async void ApplyHistoryPeriod(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount) return;
        HistoryPeriodError.Visibility = Visibility.Collapsed;
        if (HistoryFromDate.SelectedDate is not DateTime fromDate || HistoryToDate.SelectedDate is not DateTime toDate)
        {
            ShowHistoryError("Выберите дату начала и дату окончания периода.");
            return;
        }

        var from = DateOnly.FromDateTime(fromDate);
        var through = DateOnly.FromDateTime(toDate);
        if (from > through)
        {
            ShowHistoryError("Дата начала не должна быть позже даты окончания.");
            return;
        }
        if (through == DateOnly.MaxValue)
        {
            ShowHistoryError("Выберите более раннюю дату окончания.");
            return;
        }

        await RefreshOperations(1, from, through.AddDays(1));
    }

    private async void ResetHistoryPeriod(object sender, RoutedEventArgs e)
    {
        if (await RefreshOperations(1, null, null))
        {
            HistoryFromDate.SelectedDate = null;
            HistoryToDate.SelectedDate = null;
        }
    }

    private void ShowHistoryError(string message)
    {
        HistoryPeriodError.Text = message;
        HistoryPeriodError.Visibility = Visibility.Visible;
    }

    private async void AddTransaction(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount) return;
        var owner = api.CurrentUserId ?? Guid.Empty;
        pendingSubmissions.TryGetValue(owner, out var submission);
        if (submission is null && (!accounts.Any(a => !a.IsArchived) || categories.Length == 0))
        {
            MessageBox.Show(this, "Сначала создайте счёт и категорию.", "Добавление операции");
            return;
        }
        submission ??= new TransactionSubmission(api);
        pendingSubmissions[owner] = submission;
        var availableAccounts = accounts.Where(a => !a.IsArchived || a.Id == submission.PendingRequest?.AccountId).ToArray();
        var dialog = new TransactionWindow(api, availableAccounts, categories, submission) { Owner = this };
        var saved = dialog.ShowDialog() == true;
        if (!submission.HasUncertainOutcome) pendingSubmissions.Remove(owner);
        if (saved || owner != (api.CurrentUserId ?? Guid.Empty)) await Reload();
    }

    private void SessionChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
        SessionLoginButton.Visibility = api.IsSessionExpired ? Visibility.Visible : Visibility.Collapsed);

    private async void SignInAgain(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount) return;
        if (new LoginWindow(api) { Owner = this }.ShowDialog() == true) await Reload();
    }

    private async void RefreshData(object sender, RoutedEventArgs e) => await Reload();

    private async void AddAccount(object sender, RoutedEventArgs e)
    {
        var form = new EntryWindow("Новый счёт");
        form.AddText("name", "Название"); form.AddText("amount", "Начальный остаток, ₽", "0");
        form.Submit = async () =>
        {
            await api.SendAsync<AccountDto>("accounts", new CreateAccountRequest(ValidateName(form.Text("name")), ParseMoney(form.Text("amount"), openingBalance: true)));
        };
        form.Owner = this;
        if (form.ShowDialog() == true) await Reload();
    }

    private async void RenameAccount(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount || sender is not Button { Tag: Guid accountId }) return;
        var account = accounts.FirstOrDefault(a => a.Id == accountId);
        if (account is null) return;

        var form = new EntryWindow("Переименование счёта") { Owner = this };
        form.AddText("name", "Название", account.Name);
        var submitting = false;
        form.Closing += (_, args) => args.Cancel = submitting;
        form.Submit = async () =>
        {
            submitting = true;
            try
            {
                await api.SendAsync<AccountDto>($"accounts/{accountId}",
                    new RenameAccountRequest(ValidateName(form.Text("name"))), HttpMethod.Put);
            }
            finally
            {
                submitting = false;
            }
        };

        if (form.ShowDialog() == true) await Reload();
    }

    private async void ArchiveAccount(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount || sender is not Button { Tag: Guid accountId }) return;
        var account = accounts.FirstOrDefault(a => a.Id == accountId);
        if (account is null || account.IsArchived) return;

        var confirmation = MessageBox.Show(this,
            $"Архивировать счёт «{account.Name}»?\n\nИстория операций и баланс сохранятся. Добавлять новые операции по этому счёту будет нельзя.",
            "Архивирование счёта", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirmation != MessageBoxResult.Yes) return;

        savingAccount = true;
        AccountsList.IsEnabled = false;
        try
        {
            await api.SendAsync<AccountDto>($"accounts/{accountId}/archive");
            await Reload();
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            MessageBox.Show(this,
                exception is HttpRequestException ? "Сервер недоступен. Проверьте запуск PersonalFinance.Api." : exception.Message,
                "Не удалось архивировать счёт", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            savingAccount = false;
            AccountsList.IsEnabled = true;
        }
    }

    private async void AddCategory(object sender, RoutedEventArgs e)
    {
        var form = new EntryWindow("Новая категория");
        form.AddText("name", "Название");
        form.AddChoices("type", "Тип", new[] { new Choice("Доход", TransactionType.Income), new Choice("Расход", TransactionType.Expense) });
        form.Submit = async () => { await api.SendAsync<CategoryDto>("categories", new CreateCategoryRequest(ValidateName(form.Text("name")), form.Selected<TransactionType>("type"))); };
        form.Owner = this;
        if (form.ShowDialog() == true) await Reload();
    }

    private async void SetBudget(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount) return;
        var today = FinanceValidation.Today();
        var year = today.Year;
        var month = today.Month;
        if (page == "Бюджеты" && !TryReadBudgetPeriod(out year, out month)) return;
        await OpenBudgetForm(year, month);
    }

    private async void EditBudget(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount || sender is not Button { Tag: BudgetSummaryDto budget }) return;
        await OpenBudgetForm(budget.Year, budget.Month, budget.CategoryId);
    }

    private Task<BudgetReportDto[]> GetBudgets(int year, int month) =>
        api.GetAsync<BudgetReportDto[]>(FormattableString.Invariant($"budgets?year={year}&month={month}"));

    private static string BudgetPeriodText(int year, int month) =>
        new DateTime(year, month, 1).ToString("MMMM yyyy", CultureInfo.GetCultureInfo("ru-RU"));

    private bool TryReadBudgetPeriod(out int year, out int month)
    {
        year = 0;
        month = BudgetMonthBox.SelectedValue is int selectedMonth ? selectedMonth : 0;
        if (month < 1 || month > 12 ||
            !int.TryParse(BudgetYearBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out year) ||
            year < 1 || year > 9999)
        {
            ShowBudgetError("Выберите месяц и укажите год от 1 до 9999.");
            return false;
        }
        if (year == 9999 && month == 12)
        {
            ShowBudgetError("Выберите более ранний месяц.");
            return false;
        }
        return true;
    }

    private async void ApplyBudgetPeriod(object sender, RoutedEventArgs e)
    {
        if (loading || savingAccount) return;
        BudgetPeriodError.Visibility = Visibility.Collapsed;
        if (!TryReadBudgetPeriod(out var year, out var month)) return;

        SetLoading(true);
        try
        {
            var budgets = await GetBudgets(year, month);
            SetSelectedBudgetMonth(budgets, year, month);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            ShowBudgetError(exception is HttpRequestException
                ? "Сервер недоступен. Проверьте запуск PersonalFinance.Api."
                : exception is TaskCanceledException
                    ? "Сервер не ответил вовремя. Попробуйте ещё раз."
                    : exception.Message);
        }
        finally
        {
            SetLoading(false);
        }
    }

    private void ShowBudgetError(string message)
    {
        BudgetPeriodError.Text = message;
        BudgetPeriodError.Visibility = Visibility.Visible;
    }

    private void SetSelectedBudgetMonth(BudgetReportDto[] budgets, int year, int month)
    {
        selectedMonthBudgets = budgets;
        budgetYear = year;
        budgetMonth = month;
        BudgetMonthBox.SelectedValue = month;
        BudgetYearBox.Text = year.ToString(CultureInfo.InvariantCulture);
        BudgetPeriodError.Visibility = Visibility.Collapsed;
        if (page == "Бюджеты")
        {
            ShowBudgets(budgets, year, month);
            PeriodLabel.Text = BudgetPeriodText(year, month);
        }
    }

    private void ShowBudgets(BudgetReportDto[] budgets, int year, int month)
    {
        BudgetTitle.Text = "Бюджеты — " + BudgetPeriodText(year, month);
        BudgetList.ItemsSource = budgets.Select(b => new
        {
            b.Budget,
            Category = b.CategoryName,
            Summary = $"{Money(b.Budget.Spent)} из {Money(b.Budget.Limit)}",
            Percent = Math.Min(100m, b.Budget.Spent / b.Budget.Limit * 100m),
            BarColor = b.Budget.Status == BudgetStatus.Exceeded ? "#B65539" : "#805EFF",
            Status = b.Budget.Remaining < 0 ? "Превышение: " + Money(-b.Budget.Remaining) : "Осталось: " + Money(b.Budget.Remaining)
        }).ToArray();
        BudgetEmptyLabel.Visibility = budgets.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task OpenBudgetForm(int year, int month, Guid? categoryId = null)
    {
        var expenseCategories = categories.Where(c => c.Type == TransactionType.Expense).ToArray();
        if (expenseCategories.Length == 0) { MessageBox.Show(this, "Сначала создайте категорию расходов."); return; }
        if (categoryId.HasValue && expenseCategories.All(c => c.Id != categoryId.Value)) return;

        BudgetReportDto[] budgets;
        SetLoading(true);
        try
        {
            budgets = await GetBudgets(year, month);
            if (page == "Бюджеты") SetSelectedBudgetMonth(budgets, year, month);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            var message = exception is HttpRequestException ? "Сервер недоступен. Проверьте запуск PersonalFinance.Api." : exception.Message;
            if (page == "Бюджеты") ShowBudgetError(message);
            else MessageBox.Show(this, message, "Не удалось загрузить бюджет", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally
        {
            SetLoading(false);
        }

        var form = new EntryWindow("Бюджет — " + BudgetPeriodText(year, month)) { Owner = this };
        var choices = expenseCategories.Select(c => new Choice(c.Name, c.Id)).ToArray();
        var categoryBox = form.AddChoices("category", "Категория", choices);
        form.AddText("amount", "Месячный лимит, ₽");
        void FillLimit()
        {
            var id = form.Selected<Guid>("category");
            var existing = budgets.FirstOrDefault(b => b.Budget.CategoryId == id);
            form.SetText("amount", existing?.Budget.Limit.ToString("0.00", CultureInfo.GetCultureInfo("ru-RU")) ?? "");
        }
        categoryBox.SelectionChanged += (_, _) => FillLimit();
        if (categoryId.HasValue)
        {
            categoryBox.SelectedItem = choices.Single(choice => (Guid)choice.Value == categoryId.Value);
            categoryBox.IsEnabled = false;
        }
        FillLimit();
        var submitting = false;
        form.Closing += (_, args) => args.Cancel = submitting;
        form.Submit = async () =>
        {
            submitting = true;
            try
            {
                var id = form.Selected<Guid>("category");
                var path = FormattableString.Invariant($"budgets/{id}/{year}/{month}");
                await api.SendAsync<BudgetDto>(path, new SetBudgetRequest(id, year, month, ParseMoney(form.Text("amount"))), HttpMethod.Put);
            }
            finally
            {
                submitting = false;
            }
        };
        if (form.ShowDialog() == true) await Reload();
    }

    private static string ValidateName(string value)
    {
        if (!FinanceValidation.IsValidName(value)) throw new InvalidOperationException(FinanceValidation.NameError);
        return value.Trim();
    }

    private static decimal ParseMoney(string value, bool openingBalance = false)
    {
        var message = openingBalance ? FinanceValidation.OpeningBalanceError : FinanceValidation.AmountError;
        if (!FinanceValidation.TryParseMoney(value, out var amount) ||
            !(openingBalance ? FinanceValidation.IsValidOpeningBalance(amount) : FinanceValidation.IsValidPositiveAmount(amount)))
            throw new InvalidOperationException(message);
        return amount;
    }
}

public record FinanceTransaction(DateTime Date, string Description, string Category, string Account, decimal Amount, bool IsIncome)
{
    public string DateText => Date.ToString("dd.MM.yyyy");
    public string AmountText => (IsIncome ? "+ " : "− ") + MainWindow.Money(Amount);
}
