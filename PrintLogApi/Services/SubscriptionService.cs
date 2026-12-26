using AutoMapper;
using Microsoft.ApplicationInsights;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PrintLogApi.Exceptions;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Subscription;
using PrintLogApi.Models.Stripe;
using PrintLogApi.Services.PlanLimits;
using Stripe;
using Stripe.Checkout;
using PlanTier = PrintLogApi.Services.PlanLimits.PlanTier;

namespace PrintLogApi.Services;

public class SubscriptionService : ISubscriptionService
{
    private readonly PrintLogContext _context;
    private readonly IMapper _mapper;
    private readonly TelemetryClient _telemetry;
    private readonly StripeOptions _stripeOptions;
    private readonly INotificationService _notificationService;
    private readonly IMediaStorageQuotaService _quota;
    private readonly Spoolman.ISpoolmanConnectionService _spoolman;
    private readonly IPlanLimits _planLimits;

    public SubscriptionService(
        PrintLogContext context,
        IMapper mapper,
        TelemetryClient telemetry,
        IOptions<StripeOptions> stripeOptions,
        INotificationService notificationService,
        IMediaStorageQuotaService quota,
        Spoolman.ISpoolmanConnectionService spoolman,
        IPlanLimits planLimits)
    {
        _context = context;
        _mapper = mapper;
        _telemetry = telemetry;
        _stripeOptions = stripeOptions.Value;
        _notificationService = notificationService;
        _quota = quota;
        _spoolman = spoolman;
        _planLimits = planLimits;
    }

    public async Task<SubscriptionDto> GetSubscriptionForUser(long userId, bool includeStorage = true)
    {
        var subscription = await _context.Subscriptions
            .Where(s => s.UserId == userId)
            .AsNoTracking()
            .SingleOrDefaultAsync();

        // The billing page is about the person: their own plan, and their personal workspace's
        // storage (the workspace their plan applies to).
        var tier = await _planLimits.ForUserAsync(userId, CancellationToken.None);
        var limits = PlanLimitValues.For(tier);
        bool isPro = tier == PlanTier.Pro;

        SubscriptionDto dto;
        if (subscription == null)
        {
            dto = new SubscriptionDto
            {
                Status = "none",
                Plan = "free",
                IsPro = false,
                CancelAtPeriodEnd = false,
                CurrentPeriodEnd = null,
            };
        }
        else
        {
            dto = _mapper.Map<SubscriptionDto>(subscription);
        }

        dto.MaxImages = limits.MaxImages;
        dto.MaxImagesPerPrint = dto.MaxImages;
        dto.MaxFilesPerPrint = limits.MaxFilesPerPrint;
        dto.MaxFileStorageBytes = limits.MaxFileStorageBytes;
        // Reported usage and enforced usage read the same calculator. Reporting a smaller
        // figure than enforcement uses shows the user headroom they do not have.
        if (includeStorage)
        {
            dto.UsedFileStorageBytes = await _quota.GetUsedBytesAsync(await _quota.WorkspaceOfAsync(null, userId));
        }

        return dto;
    }

    public async Task<string> CreateCheckoutSession(long userId, string? planId, string successUrl, string cancelUrl)
    {
        var priceId = planId switch
        {
            "pro_monthly" => _stripeOptions.ProMonthlyPriceId,
            "pro_annual" => _stripeOptions.ProAnnualPriceId,
            _ => throw new SubscriptionException($"Invalid plan: {planId}")
        };

        var subscription = await _context.Subscriptions
            .Where(s => s.UserId == userId)
            .SingleOrDefaultAsync();

        string? customerId = subscription?.StripeCustomerId;

        if (string.IsNullOrEmpty(customerId))
        {
            var customerService = new CustomerService();
            var customer = await customerService.CreateAsync(new CustomerCreateOptions
            {
                Metadata = new Dictionary<string, string>
                {
                    { "userId", userId.ToString() }
                }
            });
            customerId = customer.Id;

            if (subscription == null)
            {
                subscription = new Models.Subscription
                {
                    UserId = userId,
                    StripeCustomerId = customerId,
                    Status = SubscriptionStatus.None,
                    Plan = SubscriptionPlan.Free,
                    CreatedById = userId,
                    UpdatedById = userId
                };
                _context.Subscriptions.Add(subscription);
            }
            else
            {
                subscription.StripeCustomerId = customerId;
                subscription.UpdatedById = userId;
            }

            await _context.SaveChangesAsync();
        }

        var sessionService = new SessionService();
        var session = await sessionService.CreateAsync(new SessionCreateOptions
        {
            Customer = customerId,
            PaymentMethodTypes = new List<string> { "card" },
            LineItems = new List<SessionLineItemOptions>
            {
                new SessionLineItemOptions
                {
                    Price = priceId,
                    Quantity = 1
                }
            },
            Mode = "subscription",
            SuccessUrl = successUrl,
            CancelUrl = cancelUrl,
            Metadata = new Dictionary<string, string>
            {
                { "userId", userId.ToString() }
            },
            SubscriptionData = new SessionSubscriptionDataOptions
            {
                Metadata = new Dictionary<string, string>
                {
                    { "userId", userId.ToString() }
                }
            }
        });

        _telemetry.TrackEvent("Subscription_CheckoutSessionCreated", new Dictionary<string, string>
        {
            { "userId", userId.ToString() },
            { "planId", planId }
        });

        return session.Url;
    }

    public async Task<string> CreateCustomerPortalSession(long userId, string returnUrl)
    {
        var subscription = await _context.Subscriptions
            .Where(s => s.UserId == userId)
            .AsNoTracking()
            .SingleOrDefaultAsync();

        if (subscription == null || string.IsNullOrEmpty(subscription.StripeCustomerId))
            throw new SubscriptionException("No Stripe customer found for this user.");

        var sessionService = new Stripe.BillingPortal.SessionService();
        var session = await sessionService.CreateAsync(new Stripe.BillingPortal.SessionCreateOptions
        {
            Customer = subscription.StripeCustomerId,
            ReturnUrl = returnUrl
        });

        return session.Url;
    }

    public async Task HandleStripeWebhook(string json, string signature)
    {
        // The controller answers 503 before this, but a blank secret must never reach
        // ConstructEvent from any caller: Stripe.net accepts a payload signed with an empty key.
        if (string.IsNullOrWhiteSpace(_stripeOptions.WebhookSecret))
            throw new InvalidOperationException("Stripe:WebhookSecret is not configured.");

        var stripeEvent = EventUtility.ConstructEvent(json, signature, _stripeOptions.WebhookSecret);

        switch (stripeEvent.Type)
        {
            case EventTypes.CheckoutSessionCompleted:
                await HandleCheckoutSessionCompleted(stripeEvent);
                break;
            case EventTypes.CustomerSubscriptionUpdated:
                await HandleSubscriptionUpdated(stripeEvent);
                break;
            case EventTypes.CustomerSubscriptionDeleted:
                await HandleSubscriptionDeleted(stripeEvent);
                break;
            case EventTypes.InvoicePaymentFailed:
                await HandlePaymentFailed(stripeEvent);
                break;
        }
    }

    public async Task CancelSubscriptionAtPeriodEnd(long userId)
    {
        var subscription = await _context.Subscriptions
            .Where(s => s.UserId == userId && s.Status == SubscriptionStatus.Active)
            .SingleOrDefaultAsync();

        if (subscription == null || string.IsNullOrEmpty(subscription.StripeSubscriptionId))
            return;

        var stripeService = new Stripe.SubscriptionService();
        await stripeService.UpdateAsync(subscription.StripeSubscriptionId, new SubscriptionUpdateOptions
        {
            CancelAtPeriodEnd = true
        });

        subscription.CancelAtPeriodEnd = true;
        await _context.SaveChangesAsync();

        _telemetry.TrackEvent("Subscription_MarkedForCancellation", new Dictionary<string, string>
        {
            { "userId", userId.ToString() }
        });
    }

    public async Task CancelSubscriptionImmediately(long userId)
    {
        var subscription = await _context.Subscriptions
            .Where(s => s.UserId == userId && s.Status == SubscriptionStatus.Active)
            .SingleOrDefaultAsync();

        if (subscription == null || string.IsNullOrEmpty(subscription.StripeSubscriptionId))
            return;

        var stripeService = new Stripe.SubscriptionService();
        await stripeService.CancelAsync(subscription.StripeSubscriptionId);

        subscription.Status = SubscriptionStatus.Canceled;
        subscription.CanceledAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync();

        await ApplySpoolmanTierBestEffort(subscription.UserId);

        _telemetry.TrackEvent("Subscription_CanceledImmediately", new Dictionary<string, string>
        {
            { "userId", userId.ToString() }
        });
    }

    public async Task ResumeSubscription(long userId)
    {
        var subscription = await _context.Subscriptions
            .Where(s => s.UserId == userId && s.Status == SubscriptionStatus.Active && s.CancelAtPeriodEnd)
            .SingleOrDefaultAsync();

        if (subscription == null || string.IsNullOrEmpty(subscription.StripeSubscriptionId))
            return;

        var stripeService = new Stripe.SubscriptionService();
        await stripeService.UpdateAsync(subscription.StripeSubscriptionId, new SubscriptionUpdateOptions
        {
            CancelAtPeriodEnd = false
        });

        subscription.CancelAtPeriodEnd = false;
        subscription.CanceledAt = null;
        await _context.SaveChangesAsync();

        _telemetry.TrackEvent("Subscription_Resumed", new Dictionary<string, string>
        {
            { "userId", userId.ToString() }
        });
    }

    private async Task HandleCheckoutSessionCompleted(Event stripeEvent)
    {
        var session = stripeEvent.Data.Object as Session;
        if (session == null) return;

        var stripeSubscriptionId = session.SubscriptionId;
        var customerId = session.CustomerId;

        var subscriptionService = new Stripe.SubscriptionService();
        var stripeSubscription = await subscriptionService.GetAsync(stripeSubscriptionId);

        var subscription = await _context.Subscriptions
            .Where(s => s.StripeCustomerId == customerId)
            .SingleOrDefaultAsync();

        if (subscription == null)
        {
            if (session.Metadata.TryGetValue("userId", out var userIdStr) && long.TryParse(userIdStr, out var userId))
            {
                subscription = await _context.Subscriptions
                    .Where(s => s.UserId == userId)
                    .SingleOrDefaultAsync();

                if (subscription == null)
                {
                    subscription = new Models.Subscription
                    {
                        UserId = userId,
                        StripeCustomerId = customerId,
                        CreatedById = userId,
                        UpdatedById = userId
                    };
                    _context.Subscriptions.Add(subscription);
                }
            }
            else
            {
                return;
            }
        }

        var stripeItem = stripeSubscription.Items.Data.FirstOrDefault();
        var priceId = stripeItem?.Price.Id;

        subscription.StripeSubscriptionId = stripeSubscriptionId;
        subscription.StripePriceId = priceId;
        // The subscription's live status, not "Active": Stripe does not order or deduplicate
        // deliveries, so this event can arrive (late, retried or resent) after the subscription
        // was canceled, and a canceled subscription sends nothing afterwards to correct it.
        subscription.Status = MapStripeStatus(stripeSubscription.Status);
        subscription.Plan = MapPriceIdToPlan(priceId);
        subscription.CurrentPeriodStart = stripeItem?.CurrentPeriodStart;
        subscription.CurrentPeriodEnd = stripeItem?.CurrentPeriodEnd;
        subscription.CancelAtPeriodEnd = stripeSubscription.CancelAtPeriodEnd;

        if (stripeSubscription.CanceledAt.HasValue)
            subscription.CanceledAt = stripeSubscription.CanceledAt;

        await _context.SaveChangesAsync();

        await ApplySpoolmanTierBestEffort(subscription.UserId);

        if (subscription.Status != SubscriptionStatus.Active)
        {
            _telemetry.TrackEvent("Subscription_CheckoutCompletedNotActive", new Dictionary<string, string>
            {
                { "userId", subscription.UserId.ToString() },
                { "status", stripeSubscription.Status ?? "" }
            });
            return;
        }

        _telemetry.TrackEvent("Subscription_Activated", new Dictionary<string, string>
        {
            { "userId", subscription.UserId.ToString() },
            { "plan", subscription.Plan.ToString() }
        });

        try
        {
            var planDisplay = subscription.Plan switch
            {
                SubscriptionPlan.ProMonthly => "Pro Monthly",
                SubscriptionPlan.ProAnnual => "Pro Annual",
                _ => "Pro"
            };
            await _notificationService.CreateSubscriptionActivatedNotification(subscription.UserId, planDisplay);
        }
        catch (Exception ex)
        {
            _telemetry.TrackException(ex);
        }
    }

    private async Task HandleSubscriptionUpdated(Event stripeEvent)
    {
        var eventSubscription = stripeEvent.Data.Object as Stripe.Subscription;
        if (eventSubscription == null) return;

        var subscription = await _context.Subscriptions
            .Where(s => s.StripeSubscriptionId == eventSubscription.Id)
            .SingleOrDefaultAsync();

        if (subscription == null) return;

        // The subscription's live state, not the event's snapshot, for the same reason as
        // checkout.session.completed: Stripe does not order or deduplicate deliveries, so an
        // "active" snapshot can be processed after customer.subscription.deleted, and nothing
        // afterwards would take Pro back.
        var stripeSubscription = await new Stripe.SubscriptionService().GetAsync(eventSubscription.Id);

        var stripeItem = stripeSubscription.Items.Data.FirstOrDefault();
        var priceId = stripeItem?.Price.Id;

        subscription.StripePriceId = priceId;
        subscription.Status = MapStripeStatus(stripeSubscription.Status);
        subscription.Plan = MapPriceIdToPlan(priceId);
        subscription.CurrentPeriodStart = stripeItem?.CurrentPeriodStart;
        subscription.CurrentPeriodEnd = stripeItem?.CurrentPeriodEnd;
        subscription.CancelAtPeriodEnd = stripeSubscription.CancelAtPeriodEnd;

        if (stripeSubscription.CanceledAt.HasValue)
            subscription.CanceledAt = stripeSubscription.CanceledAt;

        await _context.SaveChangesAsync();

        await ApplySpoolmanTierBestEffort(subscription.UserId);

        _telemetry.TrackEvent("Subscription_Updated", new Dictionary<string, string>
        {
            { "userId", subscription.UserId.ToString() },
            { "status", subscription.Status.ToString() },
            { "plan", subscription.Plan.ToString() }
        });
    }

    private async Task HandleSubscriptionDeleted(Event stripeEvent)
    {
        var stripeSubscription = stripeEvent.Data.Object as Stripe.Subscription;
        if (stripeSubscription == null) return;

        var subscription = await _context.Subscriptions
            .Where(s => s.StripeSubscriptionId == stripeSubscription.Id)
            .SingleOrDefaultAsync();

        if (subscription == null) return;

        subscription.Status = SubscriptionStatus.Canceled;
        subscription.Plan = SubscriptionPlan.Free;
        subscription.CanceledAt = DateTimeOffset.UtcNow;

        await _context.SaveChangesAsync();

        await ApplySpoolmanTierBestEffort(subscription.UserId);

        try
        {
            await _notificationService.CreateSubscriptionCanceledNotification(subscription.UserId);
        }
        catch (Exception ex)
        {
            _telemetry.TrackException(ex);
        }

        _telemetry.TrackEvent("Subscription_Canceled", new Dictionary<string, string>
        {
            { "userId", subscription.UserId.ToString() }
        });
    }

    private async Task HandlePaymentFailed(Event stripeEvent)
    {
        var invoice = stripeEvent.Data.Object as Invoice;
        if (invoice == null) return;

        var subscription = await _context.Subscriptions
            .Where(s => s.StripeCustomerId == invoice.CustomerId)
            .SingleOrDefaultAsync();

        if (subscription == null) return;

        subscription.Status = SubscriptionStatus.PastDue;

        await _context.SaveChangesAsync();

        await ApplySpoolmanTierBestEffort(subscription.UserId);

        try
        {
            await _notificationService.CreateSubscriptionPaymentFailedNotification(subscription.UserId);
        }
        catch (Exception ex)
        {
            _telemetry.TrackException(ex);
        }

        _telemetry.TrackEvent("Subscription_PaymentFailed", new Dictionary<string, string>
        {
            { "userId", subscription.UserId.ToString() }
        });
    }

    /// <summary>
    /// Pauses or resumes the user's Spoolman connections to match the status just saved (#175):
    /// a downgrade keeps the oldest active, a re-subscribe resumes the rest. Best-effort, because
    /// the status is already committed and the webhook must still succeed; authentication
    /// re-applies the tier defensively in any case.
    /// </summary>
    private async Task ApplySpoolmanTierBestEffort(long userId)
    {
        try
        {
            await _spoolman.ApplyTierAsync(userId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _telemetry.TrackException(ex);
        }
    }

    private SubscriptionPlan MapPriceIdToPlan(string? priceId)
    {
        if (priceId == _stripeOptions.ProMonthlyPriceId) return SubscriptionPlan.ProMonthly;
        if (priceId == _stripeOptions.ProAnnualPriceId) return SubscriptionPlan.ProAnnual;
        return SubscriptionPlan.Free;
    }

    /// <summary>
    /// Only <c>active</c> and <c>trialing</c> grant Pro. Anything else, including <c>incomplete</c>,
    /// <c>incomplete_expired</c>, <c>paused</c> and any status Stripe adds later, maps to a status
    /// that does not.
    /// </summary>
    private static SubscriptionStatus MapStripeStatus(string? stripeStatus)
    {
        return stripeStatus switch
        {
            "active" => SubscriptionStatus.Active,
            "past_due" => SubscriptionStatus.PastDue,
            "canceled" => SubscriptionStatus.Canceled,
            "unpaid" => SubscriptionStatus.PastDue,
            "trialing" => SubscriptionStatus.Active,
            _ => SubscriptionStatus.None
        };
    }
}
