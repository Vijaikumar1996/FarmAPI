using ClosedXML.Excel;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.InkML;
using FarmAPI.Data;
using FarmAPI.Entities;
using FarmAPI.Interface;
using FarmAPI.Utils;
using FarmManagement.Entities;
using FarmManagement.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using static FarmAPI.DTOs.DeliveryPlanningDto;
using static FarmAPI.Utils.Constant;

public class DeliveryPlanningService : IDeliveryPlanningService
{
    private readonly FarmDbContext _context;
    private readonly ICurrentUserService _currentUser;

    public DeliveryPlanningService(FarmDbContext context, ICurrentUserService currentUser)
    {
        _context = context;
        _currentUser = currentUser;
    }

    public async Task<DeliveryGenerationStatusDto> GetGenerationStatusAsync(
    DateOnly deliveryDate)
    {
        var query = _context.DeliveryDetails
            .AsNoTracking()
            .Where(x => x.DeliveryDate == deliveryDate);

        var total = await query.CountAsync();

        if (total == 0)
        {
            return new DeliveryGenerationStatusDto
            {
                DeliveryDate = deliveryDate,
                IsGenerated = false
            };
        }

        var latest = await query
            .OrderByDescending(x => x.GeneratedAt)
            .Select(x => new
            {
                x.GeneratedAt,
                UserName = ""
            })
            .FirstAsync();

        return new DeliveryGenerationStatusDto
        {
            DeliveryDate = deliveryDate,
            IsGenerated = true,
            TotalDeliveries = total,
            GeneratedAt = latest.GeneratedAt,
            GeneratedBy = latest.UserName
        };
    }

    public async Task<GenerateDeliveryResponse> GenerateDeliveryAsync(
     GenerateDeliveryRequest request)
    {
        long userId = _currentUser.UserId;
        using var transaction = await _context.Database.BeginTransactionAsync();

        try
        {
            // ===========================
            // Delete existing deliveries
            // ===========================
            await _context.DeliveryDetails
                .Where(x => x.DeliveryDate == request.DeliveryDate)
                .ExecuteDeleteAsync();

            // ===========================
            // Load active subscriptions (WITH AREA FILTER)
            // ===========================
            var subscriptions = await _context.CustomerSubscriptions
     .Include(x => x.Schedules)
     .Include(x => x.Product) // ✅ ADD
     .Include(x => x.Customer)
         .ThenInclude(c => c.Area)
     .Where(x =>
         x.IsActive &&
         x.Product.IsActive &&        // ✅ PRODUCT FILTER
         x.Customer.Area.IsActive &&
         x.StartDate <= request.DeliveryDate &&
         (x.EndDate == null || x.EndDate >= request.DeliveryDate))
     .ToListAsync();

            // ===========================
            // Load prices
            // ===========================
            var productPrices = await _context.ProductPrices
                .AsNoTracking()
                .Where(x => x.EffectiveFrom <= request.DeliveryDate)
                .ToListAsync();

            var priceDictionary = productPrices
                .GroupBy(x => x.ProductId)
                .ToDictionary(
                    x => x.Key,
                    x => x.OrderByDescending(y => y.EffectiveFrom)
                          .First()
                          .SellingPrice);

            // ===========================
            // Load customer requests (WITH AREA FILTER)
            // ===========================
            var customerRequests = await _context.CustomerRequests
     .Include(x => x.Product) // ✅ ADD
     .Include(x => x.Customer)
         .ThenInclude(c => c.Area)
     .AsNoTracking()
     .Where(x =>
         x.Status != CustomerRequestStatus.Cancelled &&
         x.IsActive &&
         x.Customer.Area.IsActive &&
         x.Product.IsActive &&     // ✅ PRODUCT FILTER
         x.EffectiveFrom <= request.DeliveryDate &&
         (x.EffectiveTo == null ||
          x.EffectiveTo >= request.DeliveryDate))
     .ToListAsync();

            List<DeliveryDetail> deliveryDetails = new();
            HashSet<long> processedRequestIds = new();

            // ===========================
            // Process subscriptions
            // ===========================
            foreach (var subscription in subscriptions)
            {
                // Extra safety check
                if (!subscription.Customer.Area.IsActive)
                    continue;

                if (!subscription.Product.IsActive)
                    continue;

                var replaceRequest = customerRequests.FirstOrDefault(x =>
                    x.SubscriptionId == subscription.Id &&
                    x.RequestAction == CustomerRequestAction.Replace);

                if (replaceRequest == null &&
                    !IsDeliveryApplicable(subscription, request.DeliveryDate))
                    continue;

                decimal quantity = GetQuantity(
                    subscription,
                    request.DeliveryDate);

                var pauseRequest = customerRequests.FirstOrDefault(x =>
                    x.SubscriptionId == subscription.Id &&
                    x.RequestAction == CustomerRequestAction.Pause);

                var deliveries = BuildDeliveries(
                    subscription,
                    pauseRequest,
                    replaceRequest,
                    quantity,
                    priceDictionary,
                    request.DeliveryDate,
                    userId);

                deliveryDetails.AddRange(deliveries);

                if (pauseRequest != null)
                    processedRequestIds.Add(pauseRequest.Id);

                if (replaceRequest != null)
                    processedRequestIds.Add(replaceRequest.Id);
            }
          
            // ===========================
            // Handle ADD requests (non-subscription)
            // ===========================
            var addRequests = customerRequests
                .Where(x =>
                    x.RequestAction == CustomerRequestAction.Add &&
                    x.SubscriptionId == null)
                .ToList();

            foreach (var addRequest in addRequests)
            {
                // Extra safety check
                if (!addRequest.Customer.Area.IsActive)
                    continue;

                if (!addRequest.Product.IsActive)
                    continue;

                deliveryDetails.Add(CreateDelivery(
                    customerId: addRequest.CustomerId,
                    subscriptionId: null,
                    requestId: addRequest.Id,
                    productId: addRequest.ProductId!.Value,
                    quantity: addRequest.Quantity ?? 1,
                    unitPrice: GetProductPrice(
                        addRequest.ProductId.Value,
                        priceDictionary),
                    deliveryDate: request.DeliveryDate,
                    userId: userId));

                processedRequestIds.Add(addRequest.Id);
            }

     //       var duplicateDeliveries = deliveryDetails
     //.GroupBy(x => new
     //{
     //    x.DeliveryDate,
     //    x.CustomerId,
     //    x.ProductId
     //})
     //.Where(g => g.Count() > 1)
     //.ToList();

            // ===========================
            // Save deliveries
            // ===========================
            if (deliveryDetails.Any())
            {
                await _context.DeliveryDetails.AddRangeAsync(deliveryDetails);
            }

            // ===========================
            // Update request statuses
            // ===========================
            if (processedRequestIds.Any())
            {
                var requests = await _context.CustomerRequests
                    .Where(x => processedRequestIds.Contains(x.Id))
                    .ToListAsync();

                foreach (var customerRequest in requests)
                {
                    if (customerRequest.Status == CustomerRequestStatus.Cancelled ||
                        customerRequest.Status == CustomerRequestStatus.Processed)
                    {
                        continue;
                    }

                    if (customerRequest.EffectiveTo.HasValue &&
                        customerRequest.EffectiveTo.Value <= request.DeliveryDate)
                    {
                        customerRequest.Status = CustomerRequestStatus.Processed;
                    }
                    else if (customerRequest.EffectiveFrom <= request.DeliveryDate)
                    {
                        customerRequest.Status = CustomerRequestStatus.InProgress;
                    }
                }
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            return new GenerateDeliveryResponse
            {
                Success = true,
                Message = "Delivery generated successfully.",
                TotalRecords = deliveryDetails.Count
            };
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    private bool IsDeliveryApplicable(
    CustomerSubscription subscription,
    DateOnly deliveryDate)
    {
        switch (subscription.FrequencyId)
        {
            case Constant.SubscriptionFrequency.Daily: // Daily
                return true;

            case Constant.SubscriptionFrequency.Weekly:  // Weekly
                return subscription.Schedules.Any(x =>
                    x.DayOfWeek == (short)deliveryDate.DayOfWeek);

            case Constant.SubscriptionFrequency.Monthly: // Monthly
                return subscription.Schedules.Any(x =>
                    x.DayOfMonth == deliveryDate.Day);

            case Constant.SubscriptionFrequency.Interval: // Interval

                if (!subscription.IntervalDays.HasValue ||
                    subscription.IntervalDays.Value <= 0)
                    return false;

                var totalDays =
                    deliveryDate.DayNumber -
                    subscription.StartDate.DayNumber;

                return totalDays % subscription.IntervalDays.Value == 0;

            default:
                return false;
        }
    }

    private decimal GetQuantity(
     CustomerSubscription subscription,
     DateOnly deliveryDate)
    {
        switch (subscription.FrequencyId)
        {
            case Constant.SubscriptionFrequency.Daily:
            case Constant.SubscriptionFrequency.Interval:

                var schedules = subscription.Schedules
                    .OrderBy(x => x.PatternOrder)
                    .ToList();

                // No pattern configured
                if (schedules.Count == 1)
                    return schedules[0].Quantity;

                var days = deliveryDate.DayNumber - subscription.StartDate.DayNumber;

                // For Interval use delivery count, not calendar days
                if (subscription.FrequencyId == Constant.SubscriptionFrequency.Interval)
                {
                    days = days / subscription.IntervalDays!.Value;
                }

                var index = days % schedules.Count;

                return schedules[index].Quantity;

            case  Constant.SubscriptionFrequency.Weekly:

                return subscription.Schedules
                    .First(x => x.DayOfWeek == (short)deliveryDate.DayOfWeek)
                    .Quantity;

            case Constant.SubscriptionFrequency.Monthly:

                return subscription.Schedules
                    .First(x => x.DayOfMonth == deliveryDate.Day)
                    .Quantity;

            default:
                throw new Exception("Unsupported frequency.");
        }
    }

    private decimal GetProductPrice(
      long productId,
      Dictionary<long, decimal> priceDictionary)
    {
        if (!priceDictionary.TryGetValue(productId, out var price))
        {
            throw new InvalidOperationException(
                $"Price not configured for Product Id : {productId}");
        }

        return price;
    }



    private List<DeliveryDetail> BuildDeliveries(
    CustomerSubscription subscription,
    CustomerRequest? pauseRequest,
    CustomerRequest? replaceRequest,
    decimal quantity,
    Dictionary<long, decimal> priceDictionary,
    DateOnly deliveryDate,
    long userId)
    {
        List<DeliveryDetail> deliveries = new();

        if (pauseRequest != null)
        {
            return deliveries;
        }

        long productId = subscription.ProductId;
        decimal finalQuantity = quantity;

        if (replaceRequest != null)
        {
            productId = replaceRequest.ProductId ?? subscription.ProductId;
            finalQuantity = replaceRequest.Quantity ?? quantity;
        }

        decimal unitPrice = GetProductPrice(
            productId,
            priceDictionary);

        deliveries.Add(CreateDelivery(
            customerId: subscription.CustomerId,
            subscriptionId: subscription.Id,
            requestId: replaceRequest?.Id,
            productId: productId,
            quantity: finalQuantity,
            unitPrice: unitPrice,
            deliveryDate: deliveryDate,
            userId: userId));

        return deliveries;
    }

    private DeliveryDetail CreateDelivery(
    long customerId,
    long? subscriptionId,
    long? requestId,
    long productId,
    decimal quantity,
    decimal unitPrice,
    DateOnly deliveryDate,
    long userId)
    {
        return new DeliveryDetail
        {
            DeliveryDate = deliveryDate,

            BillingMonth = new DateOnly(
            deliveryDate.Year,
            deliveryDate.Month,
            1),

            CustomerId = customerId,

            SubscriptionId = subscriptionId,

            RequestId = requestId,

            ProductId = productId,

            PlannedQty = quantity,

            DeliveredQty = 0,

            UnitPrice = unitPrice,

            Status = CustomerDeliveryStatus.Pending,

            GeneratedAt = DateTime.UtcNow,

            GeneratedBy = userId
        };
    }


    public async Task<List<FarmSummaryDto>> GetFarmSummaryAsync(
     DateOnly deliveryDate,
     short? categoryId)
    {
        var query = _context.DeliveryDetails
            .AsNoTracking()
            .Where(x => x.DeliveryDate == deliveryDate);

        if (categoryId.HasValue)
        {
            query = query.Where(x =>
                x.Product.CategoryId == categoryId.Value);
        }

        var result = await query
            .GroupBy(x => new
            {
                x.ProductId,
                x.Product.ProductCode,
                x.Product.ProductName,
                x.Product.LitresPerUnit,
                x.Product.DisplayOrder
            })
            .Select(g => new FarmSummaryDto
            {
                ProductId = g.Key.ProductId,

                ProductCode = g.Key.ProductCode,

                ProductName = g.Key.ProductName,

                DisplayOrder = g.Key.DisplayOrder,

                Quantity = g.Sum(x => x.PlannedQty),

                Litres = g.Key.LitresPerUnit == null
                    ? null
                    : g.Sum(x => x.PlannedQty) *
                      g.Key.LitresPerUnit.Value
            })
            .ToListAsync();

        return result
            .OrderBy(x => x.DisplayOrder ?? int.MaxValue)
            .ThenBy(x => x.ProductCode)
            .ToList();
    }

    public async Task<List<DriverLoadingDto>> GetDriverLoadingAsync(
     DateOnly deliveryDate)
    {
        var data = await _context.DeliveryDetails
            .AsNoTracking()
            .Where(x => x.DeliveryDate == deliveryDate)
            .Select(x => new
            {
                AreaId = x.Customer.AreaId,
                AreaCode = x.Customer.Area.AreaCode,
                AreaName = x.Customer.Area.AreaName,
                AreaDisplayOrder = x.Customer.Area.DisplayOrder,

                ProductId = x.ProductId,
                ProductCode = x.Product.ProductCode,
                ProductName = x.Product.ProductName,
                ProductDisplayOrder = x.Product.DisplayOrder,

                CategoryId = x.Product.CategoryId,
                CategoryName = x.Product.Category.CategoryName,

                LitresPerUnit = x.Product.LitresPerUnit,

                Quantity = x.PlannedQty
            })
            .ToListAsync();

        var result = data
            .GroupBy(x => new
            {
                x.AreaId,
                x.AreaCode,
                x.AreaName,
                x.AreaDisplayOrder
            })

            // Area order
            .OrderBy(x => x.Key.AreaDisplayOrder)
            .ThenBy(x => x.Key.AreaName)

            .Select(area => new DriverLoadingDto
            {
                AreaId = area.Key.AreaId,

                AreaCode = area.Key.AreaCode,

                AreaName = area.Key.AreaName,

                // Total litres for this area
                TotalLitres = area.Sum(x =>
                    x.Quantity * (x.LitresPerUnit ?? 0m)),

                Products = area
                    .GroupBy(x => new
                    {
                        x.ProductId,
                        x.ProductCode,
                        x.ProductName,
                        x.ProductDisplayOrder,
                        x.CategoryId,
                        x.CategoryName,
                        x.LitresPerUnit
                    })

                    // Product display order
                    .OrderBy(x => x.Key.ProductDisplayOrder ?? int.MaxValue)

                    .Select(product => new DriverLoadingItemDto
                    {
                        ProductId = product.Key.ProductId,

                        ProductCode = product.Key.ProductCode,

                        ProductName = product.Key.ProductName,

                        CategoryId = product.Key.CategoryId,

                        CategoryName = product.Key.CategoryName,

                        Quantity = product.Sum(x => x.Quantity),
                    })

                    .Where(x => x.Quantity > 0)

                    .ToList()
            })

            .Where(x => x.Products.Any())

            .ToList();

        return result;
    }


    public async Task<List<DeliveryOrderDto>> GetDeliveryBoySheetAsync(
    DateOnly deliveryDate,
    long? areaId = null)
    {
        // ============================================
        // Load delivery details
        // ============================================

        var query = _context.DeliveryDetails
            .AsNoTracking()
            .Where(x => x.DeliveryDate == deliveryDate);

        if (areaId.HasValue)
        {
            query = query.Where(
                x => x.Customer.AreaId == areaId.Value);
        }

        var data = await query
            .Select(x => new
            {
                CustomerId = x.CustomerId,
                DeliveryDetailId = x.Id,
                CustomerName = x.Customer.CustomerName,

                AreaCode = x.Customer.Area.AreaCode,

                // ========================================
                // Area Settings
                // ========================================

                GroupDeliverySheetByLocation =
                    x.Customer.Area.GroupDeliverySheetByLocation,

                ShowSpaceAfterLocation =
                    x.Customer.Area.ShowSpaceAfterLocation,

                AreaDisplayOrder = x.Customer.Area.DisplayOrder,

                DeliveryLocation =
                    x.Customer.DeliveryLocation.LocationName,

                DeliveryLocationAddress =
                    x.Customer.DeliveryLocation.Address,

                DeliveryNotes =
                    x.Customer.DeliveryNotes,

                DeliveryOrder =
                    x.Customer.DeliveryLocation.DeliveryOrder,

                HouseDoorNo =
                    x.Customer.HouseDoorNo,

                DoorNoAtEnd =
                    x.Customer.DeliveryLocation.DoorNoAtEnd,

                ProductId =
                    x.ProductId,

                ProductCode =
                    x.Product.ProductCode,

                ProductDisplayOrder =
                    x.Product.DisplayOrder,

                CategoryId =
                    x.Product.CategoryId,

                Quantity =
                    x.PlannedQty
            })
            .ToListAsync();


        // ============================================
        // Group:
        //
        // Delivery Order
        //      ↓
        // House
        //      ↓
        // Customer
        //      ↓
        // Products
        // ============================================

        var result = data

            // ========================================
            // DELIVERY ORDER / LOCATION
            // ========================================

            .GroupBy(x => new
            {
                x.AreaCode,
                x.AreaDisplayOrder,
                x.DeliveryOrder,
                x.DeliveryLocation,
                x.DeliveryLocationAddress,
                x.GroupDeliverySheetByLocation,
                x.ShowSpaceAfterLocation
            })

            .OrderBy(x => x.Key.AreaDisplayOrder)

            .ThenBy(x =>
                x.Key.DeliveryOrder)

            .Select(deliveryGroup => new DeliveryOrderDto
            {
                AreaCode =
                    deliveryGroup.Key.AreaCode,

                DeliveryOrder =
                    deliveryGroup.Key.DeliveryOrder,

                DeliveryLocation =
                    deliveryGroup.Key.DeliveryLocation,

                DeliveryLocationAddress =
                    deliveryGroup.Key.DeliveryLocationAddress,

                GroupDeliverySheetByLocation =
                    deliveryGroup.Key.GroupDeliverySheetByLocation,

                // ========================================
                // Area-level spacing setting
                // ========================================

                ShowSpaceAfterLocation =
                    deliveryGroup.Key.ShowSpaceAfterLocation,


                // ====================================
                // HOUSE
                // ====================================

                Houses = deliveryGroup

                    .GroupBy(x => x.HouseDoorNo)

                    // ====================================
                    // NATURAL HOUSE / DOOR SORTING
                    // ====================================

                    .OrderBy(x =>
                        GetHouseSortKey(x.Key))

                    .Select(houseGroup => new DeliveryHouseDto
                    {
                        HouseDoorNo =
                            houseGroup.Key,


                        // ============================
                        // CUSTOMERS INSIDE HOUSE
                        // ============================

                        Customers = houseGroup

                            .GroupBy(x => new
                            {
                                x.CustomerId,

                                x.CustomerName,

                                x.AreaCode,

                                x.DeliveryLocation,

                                x.DeliveryLocationAddress,

                                x.GroupDeliverySheetByLocation,

                                x.DoorNoAtEnd,

                                x.HouseDoorNo,

                                x.DeliveryNotes
                            })

                            .OrderBy(x =>
                                GetHouseSortKey(
                                    x.Key.HouseDoorNo))

                            .Select(customer =>
                                new DeliveryBoySheetDto
                                {
                                    CustomerId =
                                        customer.Key.CustomerId,

                                    AreaCode =
                                        customer.Key.AreaCode,

                                    CustomerName =
                                        customer.Key.CustomerName,

                                    DeliveryLocation =
                                        customer.Key.DeliveryLocation,

                                    GroupDeliverySheetByLocation =
                                        customer.Key
                                            .GroupDeliverySheetByLocation,

                                    DeliveryNotes =
                                        customer.Key.DeliveryNotes,


                                    // ====================
                                    // ADDRESS
                                    // ====================

                                    Address =
                                        customer.Key.DoorNoAtEnd

                                            ? string.Join(
                                                ", ",
                                                new[]
                                                {
                                                $"{customer.Key.DeliveryLocation} - {customer.Key.HouseDoorNo}",

                                                customer.Key
                                                    .DeliveryLocationAddress
                                                }
                                                .Where(x =>
                                                    !string.IsNullOrWhiteSpace(x)))

                                            : string.Join(
                                                ", ",
                                                new[]
                                                {
                                                customer.Key.HouseDoorNo,

                                                customer.Key
                                                    .DeliveryLocation,

                                                customer.Key
                                                    .DeliveryLocationAddress
                                                }
                                                .Where(x =>
                                                    !string.IsNullOrWhiteSpace(x))),


                                    // ====================
                                    // MILK PRODUCTS
                                    // ====================

                                    MilkProducts = customer

                                        .Where(x =>
                                            x.CategoryId ==
                                            Constant
                                                .ProductCategory
                                                .Milk)

                                        .GroupBy(x => new
                                        {
                                            x.DeliveryDetailId,

                                            x.ProductId,

                                            x.ProductCode,

                                            x.ProductDisplayOrder
                                        })

                                        .OrderBy(x =>
                                            x.Key.ProductDisplayOrder
                                            ?? int.MaxValue)

                                        .Select(product =>
                                            new DeliveryBoyProductDto
                                            {
                                                DeliveryDetailId =
                                                    product.Key.DeliveryDetailId,
                                                ProductId =
                                                    product.Key.ProductId,

                                                ProductCode =
                                                    product.Key.ProductCode,

                                                Quantity =
                                                    product.Sum(
                                                        x => x.Quantity),

                                                DisplayOrder =
                                                    product.Key
                                                        .ProductDisplayOrder
                                            })

                                        .ToList(),


                                    // ====================
                                    // OTHER PRODUCTS
                                    // ====================

                                    OtherProducts = customer

                                        .Where(x =>
                                            x.CategoryId !=
                                            Constant
                                                .ProductCategory
                                                .Milk)

                                        .GroupBy(x => new
                                        {
                                            x.ProductId,

                                            x.ProductCode,

                                            x.ProductDisplayOrder
                                        })

                                        .OrderBy(x =>
                                            x.Key.ProductDisplayOrder
                                            ?? int.MaxValue)

                                        .Select(product =>
                                            new DeliveryBoyProductDto
                                            {
                                                ProductId =
                                                    product.Key.ProductId,

                                                ProductCode =
                                                    product.Key.ProductCode,

                                                Quantity =
                                                    product.Sum(
                                                        x => x.Quantity),

                                                DisplayOrder =
                                                    product.Key
                                                        .ProductDisplayOrder
                                            })

                                        .ToList()
                                })

                            .ToList()
                    })

                    .ToList()
            })

            .ToList();


        return result;
    }


    // ==================================================
    // NATURAL HOUSE / DOOR NUMBER SORT
    // ==================================================
    //
    // This handles values like:
    //
    // A1
    // A2
    // A10
    //
    // S1
    // S2
    // S10
    //
    // A1 25
    // A1 101
    // A1 205
    // A1 1502
    //
    // 12
    // 12A
    // 12B
    //
    // Vasanth Nivas
    //
    // Numeric portions are compared as numbers rather
    // than as strings.
    // ==================================================

    private static string GetHouseSortKey(string? houseDoorNo)
{
    if (string.IsNullOrWhiteSpace(houseDoorNo))
        return "";

    var value = houseDoorNo.Trim().ToUpperInvariant();

    var matches = Regex.Matches(value, @"\d+");

    if (matches.Count == 0)
    {
        // Text-only values
        //
        // Example:
        // Vasanth Nivas
        //
        // These will be sorted alphabetically.
        return value;
    }

    var parts = new List<string>();

    int lastIndex = 0;

    foreach (Match match in matches)
    {
        // Text before number
        var textPart =
            value.Substring(
                lastIndex,
                match.Index - lastIndex);

        if (!string.IsNullOrWhiteSpace(textPart))
        {
            parts.Add(
                textPart.Trim());
        }

        // Numeric part
        if (long.TryParse(
            match.Value,
            out var number))
        {
            // Fixed-width numeric value so that
            // lexical comparison behaves naturally.
            parts.Add(
                number.ToString("D20"));
        }

        lastIndex =
            match.Index + match.Length;
    }

    // Remaining text after the last number
    if (lastIndex < value.Length)
    {
        var remaining =
            value.Substring(lastIndex).Trim();

        if (!string.IsNullOrWhiteSpace(remaining))
        {
            parts.Add(remaining);
        }
    }

    return string.Join("|", parts);
}





public async Task<byte[]> ExportDeliveryBoySheetAsync(
     DateOnly deliveryDate,
     long? areaId)
    {
        var data = await GetDeliveryBoySheetAsync(
            deliveryDate,
            areaId);

        using var workbook = new XLWorkbook();

        var areaGroups = data
            .GroupBy(x => x.AreaCode)
            .OrderBy(x => x.Key);

        foreach (var area in areaGroups)
        {
            var worksheet = workbook.Worksheets.Add(area.Key);

            BuildDeliveryBoyWorksheet(
                worksheet,
                area.ToList(),
                deliveryDate);
        }

        using var stream = new MemoryStream();

        workbook.SaveAs(stream);

        return stream.ToArray();
    }

    private static void BuildDeliveryBoyWorksheet(
     IXLWorksheet worksheet,
     List<DeliveryOrderDto> deliveryOrders,
     DateOnly deliveryDate)
    {
        // ===========================
        // Basic validation
        // ===========================

        if (deliveryOrders == null || !deliveryOrders.Any())
        {
            worksheet.Cell(1, 1).Value = "No delivery data available.";
            return;
        }

        // ===========================
        // Title
        // ===========================

        worksheet.Cell(1, 1).Value = "Delivery Boy Sheet";

        worksheet.Range(1, 1, 1, 5).Merge();

        worksheet.Cell(1, 1).Style.Font.Bold = true;
        worksheet.Cell(1, 1).Style.Font.FontSize = 16;

        worksheet.Cell(1, 1).Style.Alignment.Horizontal =
            XLAlignmentHorizontalValues.Center;

        // ===========================
        // Information
        // ===========================

        worksheet.Cell(2, 1).Value = "Delivery Date";

        worksheet.Cell(2, 2).Value =
            deliveryDate.ToString("dd-MM-yyyy");

        worksheet.Cell(2, 4).Value = "Area";

        worksheet.Cell(2, 5).Value =
            deliveryOrders.First().AreaCode;

        worksheet.Range(2, 1, 2, 5)
            .Style.Font.Bold = true;

        // ===========================
        // Header
        // ===========================

        worksheet.Cell(4, 1).Value = "Area";
        worksheet.Cell(4, 2).Value = "Customer";
        worksheet.Cell(4, 3).Value = "Address";
        worksheet.Cell(4, 4).Value = "Milk";
        worksheet.Cell(4, 5).Value = "Other Products";

        var header = worksheet.Range(4, 1, 4, 5);

        header.Style.Font.Bold = true;
        header.Style.Font.FontColor = XLColor.White;

        header.Style.Fill.BackgroundColor =
            XLColor.FromHtml("#2563EB");

        header.Style.Alignment.Horizontal =
            XLAlignmentHorizontalValues.Center;

        header.Style.Alignment.Vertical =
            XLAlignmentVerticalValues.Center;

        // ===========================
        // Customer Details
        // ===========================

        var row = 5;

        foreach (var deliveryOrder in deliveryOrders)
        {
           

            // =====================================
            // Houses inside Delivery Order
            // =====================================

            foreach (var house in deliveryOrder.Houses)
            {


                // ---------------------------------
                // Customers in this house
                // ---------------------------------

                foreach (var customer in house.Customers)
                {
                    worksheet.Cell(row, 1).Value =
                        customer.AreaCode;

                    worksheet.Cell(row, 2).Value =
                        customer.CustomerName;

                    // =============================
                    // Address
                    // =============================

                    var addressCell = worksheet.Cell(row, 3);

                    addressCell.Value = customer.Address;

                    addressCell.Style.Alignment.WrapText = true;

                    addressCell.Style.Alignment.Vertical =
                        XLAlignmentVerticalValues.Top;

                    // =============================
                    // Milk Products
                    // =============================

                    worksheet.Cell(row, 4).Value =
                        string.Join(
                            Environment.NewLine,
                            customer.MilkProducts
                                .Select(x =>
                                    $"{FormatQuantity(x.Quantity)} {x.ProductCode}")
                        );

                    // =============================
                    // Other Products
                    // =============================

                    var otherProductLines =
      customer.OtherProducts
          .Select(x =>
              $"{FormatQuantity(x.Quantity)} {x.ProductCode}")
          .ToList();

                    if (!string.IsNullOrWhiteSpace(
                            customer.DeliveryNotes))
                    {
                        otherProductLines.Add(
                            customer.DeliveryNotes);
                    }

                    worksheet.Cell(row, 5).Value =
                        string.Join(
                            Environment.NewLine,
                            otherProductLines);

                    // =============================
                    // Row formatting
                    // =============================

                    var currentRow = worksheet.Row(row);

                    currentRow.Style.Alignment.WrapText = true;

                    currentRow.Style.Alignment.Vertical =
                        XLAlignmentVerticalValues.Top;

                    // =============================
                    // Set row height
                    // =============================

                    var addressLength =
                        customer.Address?.Length ?? 0;

                    var estimatedLines =
                        Math.Max(
                            1,
                            (int)Math.Ceiling(addressLength / 55.0)
                        );

                    var productLines =
                        Math.Max(
                            customer.MilkProducts.Count,
                            customer.OtherProducts.Count
                        );

                    var requiredLines =
                        Math.Max(
                            estimatedLines,
                            productLines
                        );

                    currentRow.Height =
      Math.Min(
          Math.Max(
              requiredLines * 20,
              40),
          150);

                    // =============================
                    // Highlight other products
                    // =============================

                    if (customer.OtherProducts.Any())
                    {
                        worksheet.Range(row, 1, row, 5)
                            .Style.Fill.BackgroundColor =
                                XLColor.Yellow;
                    }

                    row++;
                }
            }

            // ---------------------------------
            // Blank row between houses
            // ---------------------------------

            row++;

            // =====================================
            // Delivery Order Summary
            // =====================================

            if (deliveryOrder.GroupDeliverySheetByLocation)
            {
                var locationCustomers =
                    deliveryOrder.Houses
                        .SelectMany(x => x.Customers)
                        .ToList();

                var locationSummary =
                    locationCustomers
                        .SelectMany(x =>
                            x.MilkProducts
                                .Concat(x.OtherProducts))
                        .GroupBy(x => new
                        {
                            x.ProductCode,
                            x.DisplayOrder
                        })
                        .OrderBy(x =>
                            x.Key.DisplayOrder ?? int.MaxValue)
                        .ThenBy(x =>
                            x.Key.ProductCode)
                        .Select(x =>
                            $"{FormatQuantity(
                                x.Sum(p => p.Quantity))} {x.Key.ProductCode}");

                worksheet.Cell(row, 3).Value =
                    "Delivery Total";

                worksheet.Cell(row, 4).Value =
                    string.Join(", ", locationSummary);

                var summaryRange =
                    worksheet.Range(row, 1, row, 5);

                summaryRange.Style.Fill.BackgroundColor =
                    XLColor.Yellow;

                summaryRange.Style.Font.Bold = true;

                summaryRange.Style.Alignment.Horizontal =
                    XLAlignmentHorizontalValues.Center;

                summaryRange.Style.Alignment.Vertical =
                    XLAlignmentVerticalValues.Center;

                row++;

                // Blank row between delivery orders
                row++;
            }
        }

        // ===========================
        // Loading Summary
        // ===========================

        row += 1;

        worksheet.Cell(row, 1).Value =
            "Loading Summary";

        worksheet.Range(row, 1, row, 2).Merge();

        worksheet.Cell(row, 1).Style.Font.Bold = true;

        worksheet.Cell(row, 1).Style.Font.FontSize = 13;

        row++;

        worksheet.Cell(row, 1).Value =
            "Product";

        worksheet.Cell(row, 2).Value =
            "Quantity";

        var summaryHeader =
            worksheet.Range(row, 1, row, 2);

        summaryHeader.Style.Font.Bold = true;

        summaryHeader.Style.Fill.BackgroundColor =
            XLColor.LightGray;

        row++;

        // =====================================
        // Flatten:
        //
        // DeliveryOrder
        //     -> Houses
        //         -> Customers
        //             -> Products
        // =====================================

        var allCustomers =
            deliveryOrders
                .SelectMany(x => x.Houses)
                .SelectMany(x => x.Customers)
                .ToList();

        var summary =
            allCustomers

                .SelectMany(x =>
                    x.MilkProducts
                        .Concat(x.OtherProducts))

                .GroupBy(x => new
                {
                    x.ProductCode,
                    x.DisplayOrder
                })

                .OrderBy(x =>
                    x.Key.DisplayOrder ?? int.MaxValue)

                .ThenBy(x =>
                    x.Key.ProductCode);

        foreach (var product in summary)
        {
            worksheet.Cell(row, 1).Value =
                product.Key.ProductCode;

            worksheet.Cell(row, 2).Value =
                FormatQuantity(
                    product.Sum(x => x.Quantity));

            row++;
        }

        // ===========================
        // Borders
        // ===========================

        var customerTable =
            worksheet.Range(
                4,
                1,
                row - 1,
                5);

        customerTable.Style.Border.OutsideBorder =
            XLBorderStyleValues.Thin;

        customerTable.Style.Border.InsideBorder =
            XLBorderStyleValues.Thin;

        // ===========================
        // Summary Borders
        // ===========================

        // Find Loading Summary row
        var loadingSummaryCell =
            worksheet.CellsUsed()
                .FirstOrDefault(x =>
                    x.Value.ToString() == "Loading Summary");

        if (loadingSummaryCell != null)
        {
            var summaryStartRow =
                loadingSummaryCell.Address.RowNumber;

            var summaryTable =
                worksheet.Range(
                    summaryStartRow,
                    1,
                    row - 1,
                    2);

            summaryTable.Style.Border.OutsideBorder =
                XLBorderStyleValues.Thin;

            summaryTable.Style.Border.InsideBorder =
                XLBorderStyleValues.Thin;
        }

        // ===========================
        // Auto Filter
        // ===========================

        // Filtering is useful only for
        // actual customer header/data rows.
        worksheet.Range(
            4,
            1,
            row - 1,
            5)
            .SetAutoFilter();

        // ===========================
        // Freeze Header
        // ===========================

        worksheet.SheetView.FreezeRows(4);

        worksheet.SheetView.FreezeColumns(2);

        // ===========================
        // Column Widths
        // ===========================

        worksheet.Column(1).Width = 10;

        worksheet.Column(2).Width = 25;

        worksheet.Column(3).Width = 60;

        worksheet.Column(4).Width = 18;

        worksheet.Column(5).Width = 22;

        // ===========================
        // Auto Fit Rows
        // ===========================

        worksheet.Rows().AdjustToContents();

        // ===========================
        // Worksheet Style
        // ===========================

        worksheet.Style.Alignment.Vertical =
            XLAlignmentVerticalValues.Center;

        worksheet.Style.Font.FontName =
            "Calibri";

        worksheet.Style.Font.FontSize =
            12;
    }


    public async Task<DeliveryBoySheetPreviewDto> GetDeliveryBoySheetPreviewAsync(
    DateOnly deliveryDate,
    long? areaId)
    {
        var deliveryOrders =
            await GetDeliveryBoySheetAsync(
                deliveryDate,
                areaId);

        var result = new DeliveryBoySheetPreviewDto
        {
            DeliveryDate = deliveryDate.ToString("dd-MM-yyyy")
        };

        if (deliveryOrders == null ||
            !deliveryOrders.Any())
        {
            return result;
        }

        // ============================================
        // Fetch Existing Delivery Verification Details
        // ============================================

        var customerIds = deliveryOrders
            .SelectMany(x => x.Houses)
            .SelectMany(x => x.Customers)
            .Select(x => x.CustomerId)
            .Distinct()
            .ToList();

        var deliveryDetails = await _context.DeliveryDetails
            .Where(x =>
                x.DeliveryDate == deliveryDate &&
                customerIds.Contains(x.CustomerId))
            .Select(x => new
            {
                x.Id,
                x.CustomerId,
                x.ProductId,
                x.PlannedQty,
                x.DeliveredQty,
                x.Status,
                x.Remarks
            })
            .ToListAsync();

        var deliveryDetailsLookup = deliveryDetails
            .ToDictionary(x => x.Id);

        // ============================================
        // Group Delivery Orders by Area
        // ============================================

        var areas =
            deliveryOrders
                .GroupBy(x => x.AreaCode);

        foreach (var areaGroup in areas)
        {
            var firstDeliveryOrder =
                areaGroup.First();

            var area = new DeliveryAreaPreviewDto
            {
                AreaCode = areaGroup.Key,

                ShowSpaceAfterLocation =
                    firstDeliveryOrder.ShowSpaceAfterLocation
            };

            var areaDeliveryOrders =
                areaGroup.ToList();

            // ============================================
            // Each Delivery Order = One Preview Group
            // ============================================

            foreach (var deliveryOrder in areaDeliveryOrders)
            {
                var group = new DeliveryGroupPreviewDto
                {
                    GroupName =
                        deliveryOrder.DeliveryLocation ?? string.Empty,

                    ShowDeliveryTotal =
                        deliveryOrder.GroupDeliverySheetByLocation
                };

                // ========================================
                // Houses
                // ========================================

                foreach (var house in deliveryOrder.Houses)
                {
                    // ====================================
                    // Customers
                    // ====================================

                    foreach (var customer in house.Customers)
                    {
                        // --------------------------------
                        // Milk
                        // --------------------------------

                        var milkLines =
                            customer.MilkProducts
                                .Select(x =>
                                    $"{FormatQuantity(x.Quantity)} {x.ProductCode}")
                                .ToList();

                        // --------------------------------
                        // Other Products
                        // --------------------------------

                        var otherProductLines =
                            customer.OtherProducts
                                .Select(x =>
                                    $"{FormatQuantity(x.Quantity)} {x.ProductCode}")
                                .ToList();

                        // Keep DeliveryNotes in Other Products
                        // because that is what Excel currently does.

                        if (!string.IsNullOrWhiteSpace(
                                customer.DeliveryNotes))
                        {
                            otherProductLines.Add(
                                customer.DeliveryNotes);
                        }

                        // --------------------------------
                        // Structured Products
                        // --------------------------------

                        var products =
                            customer.MilkProducts
                                .Concat(customer.OtherProducts)
                                .Select(x =>
                                {
                                    deliveryDetailsLookup.TryGetValue(
                                        x.DeliveryDetailId ?? 0,
                                        out var detail);

                                    return new DeliveryPreviewProductDto
                                    {
                                        DeliveryDetailId =
                                            detail?.Id ?? x.DeliveryDetailId,

                                        ProductId =
                                            x.ProductId,

                                        ProductCode =
                                            x.ProductCode,

                                        OrderedQty =
                                            x.Quantity,

                                        DeliveredQty =
                                            detail?.DeliveredQty ?? 0,

                                        Status =
                                            detail?.Status.ToString() ?? "Pending",

                                        Remarks =
                                            detail?.Remarks
                                    };
                                })
                                .ToList();

                        // --------------------------------
                        // Customer Delivery Status
                        // --------------------------------

                        var hasVerification =
                            products.Any(x =>
                                x.DeliveredQty > 0 ||
                                x.Status == "NotDelivered" ||
                                x.Status == "PartialDelivered");

                        var deliveryStatus = "Pending";

                        if (hasVerification && products.Any())
                        {
                            if (products.All(x =>
                                x.DeliveredQty >= x.OrderedQty &&
                                x.OrderedQty > 0))
                            {
                                deliveryStatus = "Delivered";
                            }
                            else if (products.All(x =>
                                x.DeliveredQty <= 0))
                            {
                                deliveryStatus = "Not Delivered";
                            }
                            else
                            {
                                deliveryStatus = "Partially Delivered";
                            }
                        }

                        // --------------------------------
                        // Customer Delivery Remarks
                        // --------------------------------

                        var deliveryRemarks =
                            string.Join(
                                Environment.NewLine,
                                products
                                    .Select(x => x.Remarks)
                                    .Where(x =>
                                        !string.IsNullOrWhiteSpace(x))
                                    .Distinct());

                        // --------------------------------
                        // Add Customer Row
                        // --------------------------------

                        group.Rows.Add(
                            new DeliveryPreviewRowDto
                            {
                                CustomerId =
                                    customer.CustomerId,

                                AreaCode =
                                    customer.AreaCode,

                                CustomerName =
                                    customer.CustomerName,

                                Address =
                                    customer.Address ?? string.Empty,

                                Milk =
                                    string.Join(
                                        Environment.NewLine,
                                        milkLines),

                                OtherProducts =
                                    string.Join(
                                        Environment.NewLine,
                                        otherProductLines),

                                Remarks =
                                    string.Empty,

                                IsManual =
                                    false,

                                HasOtherProducts =
                                    customer.OtherProducts.Any(),

                                Products =
                                    products,

                                DeliveryStatus =
                                    deliveryStatus,

                                DeliveryRemarks =
                                    string.IsNullOrWhiteSpace(deliveryRemarks)
                                        ? null
                                        : deliveryRemarks
                            });
                    }
                }

                // ============================================
                // Delivery Total
                // ============================================

                if (deliveryOrder.GroupDeliverySheetByLocation)
                {
                    var locationCustomers =
                        deliveryOrder.Houses
                            .SelectMany(x => x.Customers)
                            .ToList();

                    var locationSummary =
                        locationCustomers
                            .SelectMany(x => x.MilkProducts)
                            .GroupBy(x => new
                            {
                                x.ProductCode,
                                x.DisplayOrder
                            })
                            .OrderBy(x =>
                                x.Key.DisplayOrder ?? int.MaxValue)
                            .ThenBy(x =>
                                x.Key.ProductCode)
                            .Select(x =>
                                $"{FormatQuantity(
                                    x.Sum(p => p.Quantity)
                                )} {x.Key.ProductCode}")
                            .ToList();

                    group.DeliveryTotal =
                        new DeliveryTotalPreviewDto
                        {
                            Label =
                                "Delivery Total",

                            Value =
                                string.Join(
                                    ", ",
                                    locationSummary)
                        };
                }

                // ============================================
                // Add Completed Group to the Area
                // ============================================

                area.Groups.Add(group);
            }

            // ============================================
            // Loading Summary
            // ============================================

            var allCustomers =
                areaDeliveryOrders
                    .SelectMany(x => x.Houses)
                    .SelectMany(x => x.Customers)
                    .ToList();

            var loadingSummary =
                allCustomers
                    .SelectMany(x =>
                        x.MilkProducts
                            .Concat(x.OtherProducts))
                    .GroupBy(x => new
                    {
                        x.ProductCode,
                        x.DisplayOrder
                    })
                    .OrderBy(x =>
                        x.Key.DisplayOrder ?? int.MaxValue)
                    .ThenBy(x =>
                        x.Key.ProductCode);

            foreach (var product in loadingSummary)
            {
                area.LoadingSummary.Add(
                    new LoadingSummaryPreviewDto
                    {
                        Product =
                            product.Key.ProductCode,

                        Quantity =
                            FormatQuantity(
                                product.Sum(x => x.Quantity))
                    });
            }

            // ============================================
            // Add Area
            // ============================================

            result.Areas.Add(area);
        }

        return result;
    }

    private static string FormatQuantity(decimal quantity)
    {
        return quantity.ToString("0.##");
    }

    public async Task<List<ExpectedDeliveryDto>> GetExpectedDeliveriesAsync(
      DateOnly deliveryDate,
      string source,
      long productId)
    {
        // ============================================================
        // Load active subscriptions
        // ============================================================

        var subscriptions = await _context.CustomerSubscriptions
            .Include(x => x.Schedules)
            .Include(x => x.Product)
            .Include(x => x.Customer)
                .ThenInclude(c => c.Area)
            .Include(x => x.Customer)
                .ThenInclude(c => c.DeliveryLocation)
            .Where(x =>
                x.IsActive &&
                x.Product.IsActive &&
                x.Customer.Area.IsActive &&
                x.StartDate <= deliveryDate &&
                (x.EndDate == null ||
                 x.EndDate >= deliveryDate))
            .ToListAsync();


        // ============================================================
        // Load active customer requests applicable for this date
        // ============================================================

        var customerRequests = await _context.CustomerRequests
            .Include(x => x.Product)
            .Include(x => x.Customer)
                .ThenInclude(c => c.Area)
            .Include(x => x.Customer)
                .ThenInclude(c => c.DeliveryLocation)
            .AsNoTracking()
            .Where(x =>
                x.Status != CustomerRequestStatus.Cancelled &&
                x.IsActive &&
                x.Customer.Area.IsActive &&
                x.Product.IsActive &&
                x.EffectiveFrom <= deliveryDate &&
                (x.EffectiveTo == null ||
                 x.EffectiveTo >= deliveryDate))
            .ToListAsync();


        var result = new List<ExpectedDeliveryDto>();


        // ============================================================
        // SUBSCRIPTION
        // ============================================================

        if (source.Equals(
                "subscription",
                StringComparison.OrdinalIgnoreCase) ||
            source.Equals(
                "all",
                StringComparison.OrdinalIgnoreCase))
        {
            foreach (var subscription in subscriptions)
            {
                // ----------------------------------------------------
                // Extra safety checks
                // ----------------------------------------------------

                if (!subscription.Customer.Area.IsActive)
                    continue;

                if (!subscription.Product.IsActive)
                    continue;


                // ----------------------------------------------------
                // Find Pause request
                // ----------------------------------------------------

                var pauseRequest = customerRequests.FirstOrDefault(x =>
                    x.SubscriptionId == subscription.Id &&
                    x.RequestAction == CustomerRequestAction.Pause);


                // ----------------------------------------------------
                // If paused, don't show this customer
                // ----------------------------------------------------

                if (pauseRequest != null)
                    continue;


                // ----------------------------------------------------
                // Find Replace request
                // ----------------------------------------------------

                var replaceRequest = customerRequests.FirstOrDefault(x =>
                    x.SubscriptionId == subscription.Id &&
                    x.RequestAction == CustomerRequestAction.Replace);


                // ----------------------------------------------------
                // If Replace exists
                // ----------------------------------------------------

                if (replaceRequest != null)
                {
                    if (!replaceRequest.ProductId.HasValue)
                        continue;

                    if (replaceRequest.Product == null)
                        continue;

                    if (!replaceRequest.Product.IsActive)
                        continue;


                    // Product filter

                    if (replaceRequest.ProductId.Value != productId)
                        continue;


                    // Quantity

                    decimal subscriptionQuantity = GetQuantity(
                        subscription,
                        deliveryDate);

                    decimal finalQuantity =
                        replaceRequest.Quantity ??
                        subscriptionQuantity;


                    // Add replacement delivery

                    result.Add(new ExpectedDeliveryDto
                    {
                        CustomerId =
                            subscription.CustomerId,

                        CustomerName =
                            subscription.Customer.CustomerName,

                        Address =
                            subscription.Customer.DeliveryLocation?.DoorNoAtEnd == true
                                ? string.Join(", ", new[]
                                {
                                $"{subscription.Customer.DeliveryLocation.LocationName} {subscription.Customer.HouseDoorNo}",
                                subscription.Customer.DeliveryLocation.Address
                                }.Where(x => !string.IsNullOrWhiteSpace(x)))
                                : string.Join(", ", new[]
                                {
                                subscription.Customer.HouseDoorNo,
                                subscription.Customer.DeliveryLocation?.LocationName,
                                subscription.Customer.DeliveryLocation?.Address
                                }.Where(x => !string.IsNullOrWhiteSpace(x))),

                        SubscriptionId =
                            subscription.Id,

                        ProductId =
                            replaceRequest.ProductId.Value,

                        ProductCode =
                            replaceRequest.Product.ProductCode,

                        ProductName =
                            replaceRequest.Product.ProductName,

                        Quantity =
                            finalQuantity,

                        Source = "Replace",

                        RequestId =
                            replaceRequest.Id
                    });

                    // Do not add the normal subscription delivery
                    continue;
                }


                // ----------------------------------------------------
                // No Replace request: normal subscription delivery
                // ----------------------------------------------------

                if (subscription.ProductId != productId)
                    continue;


                // ----------------------------------------------------
                // Check subscription schedule
                // ----------------------------------------------------

                if (!IsDeliveryApplicable(
                        subscription,
                        deliveryDate))
                {
                    continue;
                }


                // ----------------------------------------------------
                // Get normal subscription quantity
                // ----------------------------------------------------

                decimal quantity = GetQuantity(
                    subscription,
                    deliveryDate);


                // ----------------------------------------------------
                // Add normal subscription delivery
                // ----------------------------------------------------

                result.Add(new ExpectedDeliveryDto
                {
                    CustomerId =
                        subscription.CustomerId,

                    CustomerName =
                        subscription.Customer.CustomerName,

                    Address =
                        subscription.Customer.DeliveryLocation?.DoorNoAtEnd == true
                            ? string.Join(", ", new[]
                            {
                            $"{subscription.Customer.DeliveryLocation.LocationName} {subscription.Customer.HouseDoorNo}",
                            subscription.Customer.DeliveryLocation.Address
                            }.Where(x => !string.IsNullOrWhiteSpace(x)))
                            : string.Join(", ", new[]
                            {
                            subscription.Customer.HouseDoorNo,
                            subscription.Customer.DeliveryLocation?.LocationName,
                            subscription.Customer.DeliveryLocation?.Address
                            }.Where(x => !string.IsNullOrWhiteSpace(x))),

                    SubscriptionId =
                        subscription.Id,

                    ProductId =
                        subscription.ProductId,

                    ProductCode =
                        subscription.Product.ProductCode,

                    ProductName =
                        subscription.Product.ProductName,

                    Quantity =
                        quantity,

                    Source = "Subscription",

                    RequestId = null
                });
            }
        }


        // ============================================================
        // REQUEST / ADD
        // ============================================================

        if (source.Equals(
                "request",
                StringComparison.OrdinalIgnoreCase) ||
            source.Equals(
                "all",
                StringComparison.OrdinalIgnoreCase))
        {
            var addRequests = customerRequests
                .Where(x =>
                    x.RequestAction == CustomerRequestAction.Add &&
                    x.SubscriptionId == null &&
                    x.ProductId.HasValue &&
                    x.ProductId.Value == productId)
                .ToList();


            foreach (var addRequest in addRequests)
            {
                // ----------------------------------------------------
                // Safety checks
                // ----------------------------------------------------

                if (!addRequest.Customer.Area.IsActive)
                    continue;

                if (addRequest.Product == null)
                    continue;

                if (!addRequest.Product.IsActive)
                    continue;


                // ----------------------------------------------------
                // Add request delivery
                // ----------------------------------------------------

                result.Add(new ExpectedDeliveryDto
                {
                    CustomerId =
                        addRequest.CustomerId,

                    CustomerName =
                        addRequest.Customer.CustomerName,

                    Address =
                        addRequest.Customer.DeliveryLocation?.DoorNoAtEnd == true
                            ? string.Join(", ", new[]
                            {
                            $"{addRequest.Customer.DeliveryLocation.LocationName} {addRequest.Customer.HouseDoorNo}",
                            addRequest.Customer.DeliveryLocation.Address
                            }.Where(x => !string.IsNullOrWhiteSpace(x)))
                            : string.Join(", ", new[]
                            {
                            addRequest.Customer.HouseDoorNo,
                            addRequest.Customer.DeliveryLocation?.LocationName,
                            addRequest.Customer.DeliveryLocation?.Address
                            }.Where(x => !string.IsNullOrWhiteSpace(x))),

                    SubscriptionId = null,

                    ProductId =
                        addRequest.ProductId!.Value,

                    ProductCode =
                        addRequest.Product.ProductCode,

                    ProductName =
                        addRequest.Product.ProductName,

                    Quantity =
                        addRequest.Quantity ?? 1,

                    Source = "Request",

                    RequestId =
                        addRequest.Id
                });
            }
        }


        // ============================================================
        // Return sorted result
        // ============================================================

        return result
            .OrderBy(x => x.CustomerName)
            .ToList();
    }
}