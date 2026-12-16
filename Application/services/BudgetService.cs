using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.InteropServices.Marshalling;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Application.Core;
using Application.DTOs.Budgets;
using Application.DTOs.Common;
using Application.Interfaces;
using Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Persistence;
using static Application.Core.Enums;

namespace Application.services
{
    public class BudgetService(AppDbContext _dbContext) : IBudgetService
    {
        private List<Account>? _accounts;

        public async Task<Result<List<BudgetAuditResponseDto>>> GetBudgetAudit(int initiativeId, int grantId)
        {

            var result = await _dbContext.BudgetLineItemAudits
                                .Include(x => x.CreatedByUser)
                                .Include(x => x.Account)
                                .Where(x => x.InitiativeId == initiativeId
                                    && x.GrantId == grantId)
                                .Select(x => new BudgetAuditResponseDto
                                {
                                    AccountName = x.Account!.Name,
                                    Amount = x.Amount,
                                    UpdateDate = x.CreateDate,
                                    UpdatedBy = $"{x.CreatedByUser!.FirstName} {x.CreatedByUser.LastName}",
                                    Version = x.Version

                                })
                                .OrderBy(x => x.AccountName)
                                .ThenBy(x => x.UpdateDate)
                                .ToListAsync();

            return Result<List<BudgetAuditResponseDto>>.Success(result);

        }

        public async Task<BudgetDto> GetBudget(int year, int initiativeId, int grantId)
        {
            var budgetLineItemsFromDb = await _dbContext
                        .BudgetLineItems
                            .Include(x => x.Initiative)
                            .Include(x => x.Grant)
                            .Include(x => x.Account)
                                .ThenInclude(y => y!.Category!)
                            .Include(x => x.UpdatedByUser)
                        .Where(x => x.InitiativeId == initiativeId
                            && x.GrantId == grantId)
                        .ToListAsync();

            var lineItems = budgetLineItemsFromDb
                        .Select(x =>
                            BudgetLineItemResponseDto.Create
                                (x.GrantId,
                                x.InitiativeId,
                                x.AccountId,
                                x.Account!.Name,
                                x.Amount,
                                x.Account!.Category!.Id,
                                x.ItemType,
                                x.Account.Number,
                                "",
                                CategoryDto.Create(x.Account.CategoryId, x.Account.Category.Name)))
                    .ToList();


            var i = budgetLineItemsFromDb.First().Initiative!;
            var g = budgetLineItemsFromDb.First().Grant!;

            var comments = await _dbContext.BudgetComments
                .Include(x => x.EntryPerson)
                .Where(x => x.InitiativeId == initiativeId && x.GrantId == grantId)
                .ToListAsync();

            var result = new BudgetDto
            {
                Grant = GrantDto.Create(g.Id, g.Name, g.StartDate, g.EndDate, g.Fiduciary),
                Initiative = InitiativeDto.Create(i.Id, i.Name),
                InitiativeId = i.Id,
                GrantId = g.Id,
                Year = g.Year,
                AccountBalances = CreatePivotedBalances(lineItems, comments),
                // AccountBalancesPY1 = new List<AccountBalancesPYDto>
                // {
                //     new() { AccountId = 1, Amount = 100 },
                //     new() { AccountId = 2, Amount = 200  }
                // },
                // AccountBalancesPY2 = new List<AccountBalancesPYDto>
                // {
                //     new() { AccountId = 1, Amount = 300 },
                //     new() { AccountId = 2, Amount = 400  }
                // }
            };


            var header = await _dbContext.BudgetHeaders
                                    .Include(x => x.UpdatedByUser)
                                    .SingleOrDefaultAsync(x => x.InitiativeId == initiativeId && x.GrantId == grantId);

            if (header != null)
            {
                var lastUpdateDate = header.UpdatedDate;

                if (lastUpdateDate != null)
                {
                    result.LastUpdatedDate = lastUpdateDate;
                    result.LastUpdatedBy = $"{header.UpdatedByUser!.FirstName} {header.UpdatedByUser!.LastName}";
                }
            }


            return result;
        }

        public async Task<List<BudgetDto>> GetBudgetsForYear(int year)
        {
            var budgetBase = (from b in _dbContext.BudgetLineItems
                              join g in _dbContext.Grants on b.GrantId equals g.Id
                              join i in _dbContext.Initiatives on b.InitiativeId equals i.Id
                              join a in _dbContext.Accounts.Include(x => x.Category) on b.AccountId equals a.Id
                              group b by new
                              {
                                  b.InitiativeId,
                                  initiative_name = i.Name,
                                  b.GrantId,
                                  grant_name = g.Name,
                                  g.StartDate,
                                  g.EndDate,
                                  g.Fiduciary,
                                  g.StartDate.Year
                              } into grp
                              where grp.Key.StartDate.Year == year
                              orderby grp.Key.initiative_name
                              select new
                              {
                                  Grant = GrantDto.Create(grp.Key.GrantId, grp.Key.grant_name, grp.Key.StartDate, grp.Key.EndDate, grp.Key.Fiduciary),
                                  Initiative = InitiativeDto.Create(grp.Key.InitiativeId, grp.Key.initiative_name),
                                  grp.Key.InitiativeId,
                                  grp.Key.GrantId,
                                  grp.Key.Year,
                                  LineItems =
                                     grp.Select(x => new BudgetLineItemResponseDto
                                     {
                                         InitiativeId = grp.Key.InitiativeId,
                                         GrantId = grp.Key.GrantId,
                                         Amount = x.Amount,
                                         AccountId = x.AccountId,
                                         ItemType = x.ItemType,
                                         Name = x.Account!.Name,
                                         Category = CategoryDto.Create(x.Account.Category!.Id, x.Account.Category.Name),
                                         CategoryId = x.Account.CategoryId
                                     }).ToList()
                              }).ToList();


            var result = from a in budgetBase

                         select new BudgetDto
                         {
                             GrantId = a.GrantId,
                             Grant = a.Grant,
                             InitiativeId = a.InitiativeId,
                             Initiative = a.Initiative,
                             Year = a.Year,
                             AccountBalances = CreatePivotedBalances([.. a.LineItems])
                         };

            return [.. result];
        }

        private List<AccountBalancesDto> CreatePivotedBalances(List<BudgetLineItemResponseDto> items, List<BudgetComment>? comments = null)
        {
            _accounts ??= [.. _dbContext.Accounts.Include(x => x.Category)];

            var baseItems = (from a in _accounts
                             select new AccountBalancesDto
                             {
                                 AccountId = a.Id,
                                 Name = a.Name,
                                 AccountNumber = a.Number,
                                 CategoryId = a.CategoryId,
                                 Amount = items.Where(x => x.ItemType == Globals.ITEM_TYPE_BUDGET && x.AccountId == a.Id).Sum(x => x.Amount),
                                 SpentAmount = items.Where(x => x.ItemType == Globals.ITEM_TYPE_PAYMENT && x.AccountId == a.Id).Sum(x => x.Amount),
                                 CurrentAmount = items.Where(x => (x.ItemType == Globals.ITEM_TYPE_REPRO || x.ItemType == Globals.ITEM_TYPE_BUDGET) && x.AccountId == a.Id).Sum(x => x.Amount),
                                 HasRepro = items.Any(x => x.ItemType == Globals.ITEM_TYPE_REPRO && x.AccountId == a.Id),
                                 Category = CategoryDto.CreateFromDomain(_accounts.First(x => x.CategoryId == a.CategoryId).Category),
                                 Comment = CreateCommentDto(a.Id, comments)
                             }).ToList();

            return baseItems;
        }

        public static CommentDto? CreateCommentDto(int accountId, List<BudgetComment>? comments = null)
        {
            var comment = comments?.FirstOrDefault(x => x.AccountId == accountId);
            if (comment is not null)
            {
                return CommentDto.Create(
                    comment.Id,
                    comment.Text,
                    comment.EntryDate,
                    comment.EntryPerson?.Id.ToString() ?? "",
                    comment.UpdateDate,
                    comment.UpdatePerson?.Id.ToString() ?? null);
            }
            return null;
        }

        public async Task<Result<Unit>> CreateBudget(CreateBudgetRequestDto createBudgetDto)
        {
            var initiativeId = createBudgetDto.LineItems.First().InitiativeId;
            var grantId = createBudgetDto.LineItems.First().GrantId;
            var grant = await _dbContext.Grants.SingleAsync(x => x.Id == grantId);

            // check if budget records already exist for the initiative and grant
            if (_dbContext.BudgetLineItems.Any(x =>
                x.InitiativeId == initiativeId &&
                x.GrantId == grantId &&
                x.ItemType == Globals.ITEM_TYPE_BUDGET))
            {
                return Result<Unit>.Failure("A budget for the initiative and grant already exists", 400);
            }

            try
            {
                _dbContext.BudgetLineItems.AddRange(createBudgetDto.LineItems.Select(x => new BudgetLineItem
                {
                    Id = 0,
                    InitiativeId = x.InitiativeId,
                    GrantId = x.GrantId,
                    AccountId = x.AccountId,
                    Amount = x.Amount,
                    ItemType = "B",
                    CreateDate = DateTime.Now,
                    CreatedBy = createBudgetDto.CreatedBy,
                    Year = grant.Year
                }));

                _dbContext.BudgetComments.AddRange(createBudgetDto.Comments
                    .Where(x => !string.IsNullOrEmpty(x.Text))
                    .Select(x => new BudgetComment
                    {
                        Id = 0,
                        AccountId = x.AccountId,
                        InitiativeId = initiativeId,
                        GrantId = grantId,
                        Text = x.Text,
                        EntryDate = DateTime.Now,
                        EntryPersonId = createBudgetDto.CreatedBy
                    }));

                _dbContext.BudgetHeaders.Add(new BudgetHeader
                {
                    InitiativeId = initiativeId,
                    GrantId = grantId
                });

                await _dbContext.SaveChangesAsync();
            }
            catch (DbException ex)
            {
                return Result<Unit>.Failure($"{ex.Message}. Inner Ex: {ex.InnerException?.Message}", 400);
            }
            catch (Exception ex)
            {
                return Result<Unit>.Failure($"{ex.Message}. Inner Ex: {ex.InnerException?.Message}", 400);
            }

            return Result<Unit>.Success(Unit.Value);
        }

        public async Task<Result<Unit>> UpdateBudget(UpdateBudgetRequestDto updateBudgetDto)
        {
            try
            {
                var grant = await _dbContext.Grants.SingleAsync(x => x.Id == updateBudgetDto.GrantId);

                var initiativeId = updateBudgetDto.InitiativeId;
                var grantId = updateBudgetDto.GrantId;

                if (!await _dbContext.BudgetLineItems.AnyAsync(x => x.InitiativeId == initiativeId && x.GrantId == grantId))
                {
                    return Result<Unit>.Failure("Budget does not exist.", 400);
                }

                var header = await _dbContext.BudgetHeaders.SingleAsync(x => x.InitiativeId == initiativeId && x.GrantId == grantId);

                var lineItemsFromDb = await _dbContext.BudgetLineItems.Where(x => x.InitiativeId == initiativeId &&
                    x.GrantId == grantId &&
                    x.ItemType == Globals.ITEM_TYPE_BUDGET)
                    .ToListAsync();

                // zero out records from db that are not present in the LineItems list
                var deletedAccounts = from db in lineItemsFromDb
                                      join req in updateBudgetDto.LineItems
                                      on db.AccountId equals req.AccountId into itemsGroup
                                      from subItems in itemsGroup.DefaultIfEmpty()
                                      where subItems is null
                                      select db.AccountId;

                foreach (var accountId in deletedAccounts)
                {
                    var itemFromDb = lineItemsFromDb.First(x => x.AccountId == accountId);
                    itemFromDb.Amount = 0;
                    itemFromDb.UpdateDate = DateTime.Now;
                    itemFromDb.UpdatedBy = updateBudgetDto.UpdatedBy;
                }

                foreach (var u in updateBudgetDto.LineItems)
                {
                    //  update existing records
                    if (lineItemsFromDb.Any(x => x.AccountId == u.AccountId))
                    {
                        if (lineItemsFromDb.First(x => x.AccountId == u.AccountId).Amount != u.Amount)
                        {
                            var accountFromDb = lineItemsFromDb.First(x => x.AccountId == u.AccountId);
                            accountFromDb.Amount = u.Amount;
                            accountFromDb.UpdateDate = DateTime.Now;
                            accountFromDb.UpdatedBy = updateBudgetDto.UpdatedBy;
                        }
                    }
                    else
                    {
                        // add new records
                        var newLineItem = new BudgetLineItem
                        {
                            Id = 0,
                            InitiativeId = u.InitiativeId,
                            GrantId = u.GrantId,
                            AccountId = u.AccountId,
                            Amount = u.Amount,
                            ItemType = "B",
                            CreateDate = DateTime.Now,
                            CreatedBy = updateBudgetDto.UpdatedBy,
                            Year = grant.Year
                        };

                        _dbContext.BudgetLineItems.Add(newLineItem);
                    }
                }

                header.UpdatedDate = DateTime.Now;
                header.UpdatedBy = updateBudgetDto.UpdatedBy;

                await _dbContext.SaveChangesAsync();
            }
            catch (DbException ex)
            {
                return Result<Unit>.Failure($"{ex.Message}. Inner Ex: {ex.InnerException?.Message}", 400);
            }
            catch (Exception ex)
            {
                return Result<Unit>.Failure($"{ex.Message}. Inner Ex: {ex.InnerException?.Message}", 400);
            }

            return Result<Unit>.Success(Unit.Value);
        }

        public async Task<List<TransactionResponseDto>> GetLineItemsForAccount(int initiativeId, int grantId, int accountId)
        {
            var budgetLineItems = await _dbContext.BudgetLineItems
                .Where(x => x.InitiativeId == initiativeId
                        && x.GrantId == grantId
                        && x.AccountId == accountId
                        && x.ItemType == Globals.ITEM_TYPE_BUDGET)
                .Select(x => TransactionResponseDto.Create(x.Id, x.ItemType, x.CreateDate, x.Amount))
                .ToListAsync();


            var reproItems = await (from b in _dbContext.BudgetLineItems
                                    join r in _dbContext.ReproLineItems on b.Id equals r.BudgetLineItemId
                                    where b.InitiativeId == initiativeId && b.GrantId == grantId && b.AccountId == accountId
                                    select TransactionResponseDto.Create(r.ReproId, b.ItemType, b.CreateDate, b.Amount))
                            .ToListAsync();

            var disbItems = await (from b in _dbContext.BudgetLineItems
                                   where b.InitiativeId == initiativeId && b.GrantId == grantId && b.AccountId == accountId
                                      && b.ItemType == Globals.ITEM_TYPE_PAYMENT
                                   select TransactionResponseDto.Create(b.Id, b.ItemType, b.CreateDate, b.Amount))
                            .ToListAsync();

            List<TransactionResponseDto> mergedLists = [.. budgetLineItems, .. reproItems, .. disbItems];

            return [.. mergedLists.OrderBy(x => x.PostedDate)];
        }

        public async Task<List<ReproCategoryBalanceDto>> GetBalancesForCategory(int initiativeId, int grantId, int categoryId)
        {
            var accounts = _dbContext.Accounts.AsNoTracking().Where(x => x.CategoryId == categoryId).Select(x => x).ToList();

            var initiative = await _dbContext.Initiatives.FirstAsync(x => x.Id == initiativeId);
            var grant = await _dbContext.Grants.FirstAsync(x => x.Id == grantId);
            var category = await _dbContext.Categories.FirstAsync(x => x.Id == categoryId);

            var lineItems = await (from b in _dbContext.BudgetLineItems
                                   join a in _dbContext.Accounts on b.AccountId equals a.Id
                                   where b.InitiativeId == initiativeId &&
                                       b.GrantId == grantId &&
                                       b.AccountId == a.Id &&
                                       a.CategoryId == categoryId
                                   group b by new { id = a.Id, name = a.Name, itemtype = b.ItemType } into catBal
                                   select new
                                   {
                                       accountId = catBal.Key.id,
                                       accountName = catBal.Key.name,
                                       catBal.Key.itemtype,
                                       amount = catBal.Sum(x => x.Amount)
                                   }
                    )
                   .ToListAsync();

            var currentAmounts = from l in lineItems
                                 where l.itemtype == Globals.ITEM_TYPE_BUDGET || l.itemtype == Globals.ITEM_TYPE_REPRO
                                 group l by new { l.accountId, l.accountName } into catBal
                                 select new
                                 {
                                     catBal.Key,
                                     amount = catBal.Sum(x => x.amount)
                                 };

            var currentAmount_WithAccounts = from a in accounts
                                             join b in currentAmounts on a.Id equals b.Key.accountId into itemsGroup
                                             from subItems in itemsGroup.DefaultIfEmpty()
                                             orderby a.Name
                                             select new
                                             {
                                                 accountId = a.Id,
                                                 accountName = a.Name,
                                                 currentAmount = subItems != null ? subItems.amount : 0,
                                             };

            var remainingAmounts = from l in lineItems
                                   group l by new { l.accountId, l.accountName } into catBal
                                   select new
                                   {
                                       key = catBal.Key,
                                       amount = catBal.Sum(x => x.amount)
                                   };

            var query = from c in currentAmount_WithAccounts
                        join r in remainingAmounts on c.accountId equals r.key.accountId into itemsGroup
                        from subItems in itemsGroup.DefaultIfEmpty()
                        select new
                        {
                            c,
                            remainingAmount = subItems != null ? subItems.amount : 0,
                        };

            var result = (from q in query
                          select ReproCategoryBalanceDto.Create(
                            initiativeId, grantId, q.c.accountId, q.c.accountName, q.c.currentAmount,
                            q.remainingAmount, initiative.Name, grant.Name, category.Name)
                        ).ToList();

            return result;
        }

        // public async Task<List<AccountCurrentAmountDto>> GetBalancesForCategory_OLD(int initiativeId, int grantId, int categoryId)
        // {
        //     var accounts = _dbContext.Accounts.AsNoTracking().Where(x => x.CategoryId == categoryId).Select(x => x).ToList();

        //     var initiative = await _dbContext.Initiatives.FirstAsync(x => x.Id == initiativeId);
        //     var grant = await _dbContext.Grants.FirstAsync(x => x.Id == grantId);
        //     var category = await _dbContext.Categories.FirstAsync(x => x.Id == categoryId);


        //     var balances = await (from b in _dbContext.BudgetLineItems
        //                           join a in _dbContext.Accounts on b.AccountId equals a.Id
        //                           where b.InitiativeId == initiativeId &&
        //                               b.GrantId == grantId &&
        //                               b.AccountId == a.Id &&
        //                               a.CategoryId == categoryId &&
        //                               (b.ItemType == Globals.ITEM_TYPE_BUDGET || b.ItemType == Globals.ITEM_TYPE_REPRO)
        //                           group b by new { id = a.Id, name = a.Name } into catBal
        //                           orderby catBal.Key.name
        //                           select
        //                               AccountCurrentAmountDto.Create(initiativeId, grantId,
        //                                    catBal.Key.id, catBal.Key.name, catBal.Sum(x => x.Amount))
        //                     )
        //                    .ToListAsync();

        //     balances = (from a in accounts
        //                 join
        //                 b in balances on a.Id equals b.AccountId into itemsGroup
        //                 from subItems in itemsGroup.DefaultIfEmpty()
        //                 orderby a.Name
        //                 select AccountCurrentAmountDto.Create(initiativeId,
        //                             grantId,
        //                             a.Id,
        //                             a.Name,
        //                             subItems != null ? subItems.CurrentAmount : 0,
        //                             initiative.Name,
        //                             grant.Name,
        //                             category.Name)
        //                 ).ToList();

        //     return balances;

        // }

        public async Task<Result<List<TransactionResponseDto>>> GetTransactionsForAccount(BudgetType budgetType, int initiativeId, int grantId, int accountId)
        {
            var query = _dbContext.BudgetLineItems
                    .Where(x => x.InitiativeId == initiativeId && x.GrantId == grantId && x.AccountId == accountId && x.ItemType == Globals.ITEM_TYPE_BUDGET)
                    .Select(x => new
                    {
                        x.Id,
                        x.ItemType,
                        x.Amount,
                        x.InitiativeId,
                        x.GrantId,
                        x.AccountId,
                        x.CreateDate,
                        payeeName = ""
                    });


            if (budgetType == BudgetType.Current || budgetType == BudgetType.Remaining)
            {

                var repros = from b in _dbContext.BudgetLineItems
                             join
                             r in _dbContext.ReproLineItems on b.Id equals r.BudgetLineItemId
                             where b.InitiativeId == initiativeId && b.GrantId == grantId && b.AccountId == accountId
                             && (b.ItemType == Globals.ITEM_TYPE_REPRO)
                             select new
                             {
                                 Id = r.ReproId,
                                 b.ItemType,
                                 b.Amount,
                                 b.InitiativeId,
                                 b.GrantId,
                                 b.AccountId,
                                 b.CreateDate,
                                 payeeName = ""
                             };

                query = query.Union(repros);
            }

            if (budgetType == BudgetType.Remaining)
            {
                var disbs = from b in _dbContext.BudgetLineItems
                            join
                            r in _dbContext.DisbLineItems on b.Id equals r.BudgetLineItemId
                            join
                            p in _dbContext.Payees on r.PayeeId equals p.Id
                            where b.InitiativeId == initiativeId && b.GrantId == grantId && b.AccountId == accountId
                            && (b.ItemType == Globals.ITEM_TYPE_PAYMENT)
                            select new
                            {
                                Id = r.DisbId,
                                b.ItemType,
                                b.Amount,
                                b.InitiativeId,
                                b.GrantId,
                                b.AccountId,
                                b.CreateDate,
                                payeeName = p.Name
                            };

                query = query.Union(disbs);
            }


            var items = await query.ToListAsync();

            var result = from q in items
                         select TransactionResponseDto.Create(q.Id, q.ItemType, q.CreateDate, q.Amount, q.payeeName);

            return Result<List<TransactionResponseDto>>.Success([.. result.OrderBy(x => x.PostedDate)]);
        }

        public async Task<Result<List<NewBudgetCategoryDto>>> NewBudget(int initiativeId, int grantId)
        {

            var accounts = await _dbContext.Accounts.AsNoTracking().Include(x => x.Category).ToListAsync();
            var grant = await _dbContext.Grants.AsNoTracking().SingleAsync(x => x.Id == grantId);
            var priorYear1Grant = await _dbContext.Grants.AsNoTracking().SingleOrDefaultAsync(x => x.Year == grant.Year - 1 && x.Fiduciary == grant.Fiduciary);
            var priorYear2Grant = await _dbContext.Grants.AsNoTracking().SingleOrDefaultAsync(x => x.Year == grant.Year - 2 && x.Fiduciary == grant.Fiduciary);

            var accountDtos = accounts.Select(x => new NewBudgetAmountDto
            {
                Id = x.Id,
                Name = x.Name,
                CategoryId = x.CategoryId,
                Number = x.Number
            }).ToList();

            if (priorYear1Grant != null)
            {
                var priorYear1Budget = await _dbContext.BudgetLineItems
                                    .AsNoTracking()
                                    .Where(x => x.InitiativeId == initiativeId && x.GrantId == priorYear1Grant.Id && x.ItemType == Globals.ITEM_TYPE_BUDGET)
                                    .Select(x => new { x.AccountId, x.Amount })
                                    .ToListAsync();

                accountDtos = [.. from a in accountDtos
                               join p1 in priorYear1Budget on a.Id equals p1.AccountId
                                     into itemsGroup
                               from subItems in itemsGroup.DefaultIfEmpty()
                               select new NewBudgetAmountDto
                               {
                                   Id = a.Id,
                                   Name = a.Name,
                                   CategoryId = a.CategoryId,
                                   Number = a.Number,
                                   PY1Amount = subItems != null ? subItems.Amount : 0
                               }];
            }

            if (priorYear2Grant != null)
            {
                var priorYear2Budget = await _dbContext.BudgetLineItems
                                    .AsNoTracking()
                                    .Where(x => x.InitiativeId == initiativeId && x.GrantId == priorYear2Grant.Id && x.ItemType == Globals.ITEM_TYPE_BUDGET)
                                    .Select(x => new { x.AccountId, x.Amount })
                                    .ToListAsync();

                accountDtos = [.. from a in accountDtos
                               join p1 in priorYear2Budget on a.Id equals p1.AccountId
                                     into itemsGroup
                               from subItems in itemsGroup.DefaultIfEmpty()
                               select new NewBudgetAmountDto
                               {
                                    Id = a.Id,
                                    Name = a.Name,
                                    CategoryId = a.CategoryId,
                                    Number = a.Number,
                                    PY1Amount = a.PY1Amount,
                                    PY2Amount = subItems != null ? subItems.Amount : 0
                               }];
            }

            var categories = accounts.Select(x => new { x.CategoryId, x.Category!.Name, }).Distinct();


            var result = categories.Select(x => new NewBudgetCategoryDto
            {
                Id = x.CategoryId,
                Name = x.Name,
                Accounts = accountDtos.Where(y => y.CategoryId == x.CategoryId).ToList()
            })
            .ToList();


            // return await _dbContext.Categories
            //                     .AsNoTracking()
            //                     .Select(c => CategoryDto.Create(
            //                         c.Id,
            //                         c.Name,
            //                         c.Accounts.Select(a => AccountDto.Create(a.Id, a.Name, a.CategoryId, a.Number)).ToList()
            //                     )) // 2. Projects directly to DTOs in SQL, fetching only required columns
            //                     .ToListAsync();

            return Result<List<NewBudgetCategoryDto>>.Success(result);
        }


    }
}