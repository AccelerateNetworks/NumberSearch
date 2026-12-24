using Azure.Storage.Blobs;

using DnsClient;

using Flurl.Http;

using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;

using Microsoft.AspNetCore.Mvc;

using NumberSearch.DataAccess;
using NumberSearch.DataAccess.BulkVS;
using NumberSearch.DataAccess.InvoiceNinja;
using NumberSearch.DataAccess.Models;
using NumberSearch.Mvc.Models;

using Serilog;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Mail;

using ZLinq;

namespace NumberSearch.Mvc.Controllers
{
    [ApiExplorerSettings(IgnoreApi = true)]
    public class CartController(MvcConfiguration mvcConfiguration) : Controller
    {
        [HttpGet]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> IndexAsync(bool? emptyCart, string product, int? quantity)
        {
            await HttpContext.Session.LoadAsync();
            var cart = Cart.GetFromSession(HttpContext.Session);

            if (emptyCart.HasValue && emptyCart.Value)
            {
                // Replace the existing cart with a new, empty cart to empty it.
                cart = new Cart();
                var checkSet = cart.SetToSession(HttpContext.Session);
                cart = Cart.GetFromSession(HttpContext.Session);

                return View("Index", new CartResult
                {
                    Cart = cart
                });
            }
            else if (!string.IsNullOrWhiteSpace(product) && quantity is not null & quantity > 0)
            {
                var products = await Product.GetAllAsync(mvcConfiguration.PostgresqlProd);
                var productToUpdate = products.AsValueEnumerable().FirstOrDefault(x => x.Name == product);

                if (productToUpdate is not null && cart.ProductOrders is not null)
                {
                    var toRemove = cart.ProductOrders.AsValueEnumerable().Where(x => x.ProductId == productToUpdate.ProductId).FirstOrDefault();

                    if (toRemove is not null)
                    {
                        var checkRemove = cart.RemoveProduct(ref productToUpdate, ref toRemove);

                        toRemove.Quantity = quantity ?? toRemove.Quantity;

                        _ = cart.AddProduct(ref productToUpdate, ref toRemove);
                        _ = cart.SetToSession(HttpContext.Session);
                        cart = Cart.GetFromSession(HttpContext.Session);
                    }
                }
            }

            // Check cordless phone to base station ratio
            var cordless = cart.Products.AsValueEnumerable().Where(x => x.Name.Contains("DP")).ToArray();
            int handsets = 0;
            int basestations = 0;

            foreach (var item in cordless)
            {
                var productOrder = cart?.ProductOrders?.AsValueEnumerable().FirstOrDefault(x => x.ProductId == item.ProductId);
                if (productOrder is not null)
                {
                    if (item.Name.Contains("DP750"))
                    {
                        basestations += productOrder.Quantity;
                    }
                    if (item.Name.Contains("DP752"))
                    {
                        basestations += productOrder.Quantity;
                    }
                    if (item.Name.Contains("DP720"))
                    {
                        handsets += productOrder.Quantity;
                    }
                    if (item.Name.Contains("DP722"))
                    {
                        handsets += productOrder.Quantity;
                    }
                    if (item.Name.Contains("DP730"))
                    {
                        handsets += productOrder.Quantity;
                    }
                }
            }

            // 5 to 1 ratio of handsets per base station cannot be exceeded.
            if (handsets > 0 && basestations > 0 && handsets > (basestations * 5))
            {
                return View("Index", new CartResult
                {
                    Message = "❌ The hardware in your cart does not make sense. Only 5 cordless handsets can be paired to 1 base station, please add more base stations. Call us at 206-858-8757 for help!",
                    Cart = cart ?? new()
                });
            }
            else if (handsets > 0 && basestations > 0 && basestations > handsets)
            {
                return View("Index", new CartResult
                {
                    Message = "❌ The hardware in your cart does not make sense. 5 cordless handsets can be paired to 1 base station, please order fewer base stations. Call us at 206-858-8757 for help!",
                    Cart = cart ?? new()
                });
            }
            else
            {
                return View("Index", new CartResult
                {
                    Cart = cart ?? new(),
                    Message = TempData["CartMessage"] as string ?? string.Empty,
                    AlertType = TempData["CartAlertType"] as string ?? string.Empty
                });
            }

        }

        [HttpGet]
        [Route("Cart/Checkout")]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> CheckoutAsync()
        {
            await HttpContext.Session.LoadAsync();
            var cart = Cart.GetFromSession(HttpContext.Session);

            if (cart is not null && cart.ProductOrders is not null && cart.ProductOrders.Count == 0)
            {
                return View("Index", new CartResult { Cart = cart });
            }
            else if (cart is not null && cart.Order is not null)
            {
                // Create a GUID for an order to prevent multiple order submissions from repeated button clicking.
                cart.Order.OrderId = Guid.NewGuid();

                // Default to Onsite Installation if there is hardware in the cart.
                if (cart?.Products is not null && cart.Products.Count > 0)
                {
                    cart.Order.OnsiteInstallation = true;

                    // Add the call out charge and install estimate to the Cart
                    Product onsite = await Product.GetByIdAsync(Guid.Parse("b174c76a-e067-4a6a-abcf-53b6d3a848e4"), mvcConfiguration.PostgresqlProd) ?? new();
                    Product estimate = await Product.GetByIdAsync(Guid.Parse("a032b3ba-da57-4ad3-90ec-c59a3505b075"), mvcConfiguration.PostgresqlProd) ?? new();

                    // Sum all of the install time estimates.
                    var installation = GetInstallTimes(ref cart, ref onsite, ref estimate);

                    ProductOrder onsiteProduct = installation.ProductOrderOnsite;
                    ProductOrder estimateProduct = installation.ProductOrderEstimate;
                    _ = cart.AddProduct(ref onsite, ref onsiteProduct);
                    _ = cart.AddProduct(ref estimate, ref estimateProduct);
                }

                _ = cart?.SetToSession(HttpContext.Session);
            }

            return View("Order", new CartResult { Cart = cart ?? new() });
        }

        public readonly record struct InstallationProductItems(ProductOrder ProductOrderOnsite, ProductOrder ProductOrderEstimate);

        public static InstallationProductItems GetInstallTimes(ref Cart cart, ref Product onsite, ref Product estimate)
        {
            // Sum all of the install time estimates.
            decimal totalInstallTime = 0m;
            foreach (var item in cart.Products)
            {
                var quantity = cart.ProductOrders?.AsValueEnumerable().Where(x => x.ProductId == item.ProductId).FirstOrDefault();

                if (item.InstallTime > 0m && quantity is not null)
                {
                    totalInstallTime += item.InstallTime * quantity.Quantity;
                }
            }

            var productOrderOnsite = new ProductOrder
            {
                ProductOrderId = Guid.NewGuid(),
                ProductId = onsite.ProductId,
                Quantity = 1
            };

            var productOrderEstimate = new ProductOrder
            {
                ProductOrderId = Guid.NewGuid(),
                ProductId = estimate.ProductId,
                Quantity = decimal.ToInt32(Math.Ceiling(totalInstallTime))
            };

            return new InstallationProductItems(productOrderOnsite, productOrderEstimate);
        }

        // Show orders that have already been submitted.
        [HttpGet("Cart/Order/{Id}")]
        //[HttpPost("Cart/Order/{Id}")]
        //[ValidateAntiForgeryToken]
        public async Task<IActionResult> ExistingOrderAsync(Guid Id, bool? AddPortingInfo)
        {
            if (Id != Guid.Empty)
            {
                var order = await Order.GetByIdAsync(Id, mvcConfiguration.PostgresqlProd);
                if (order == null || string.IsNullOrWhiteSpace(order.Email))
                {
                    return View("Index", new CartResult
                    {
                        Message = "Couldn't find this order in our system."
                    });
                }

                if (order.MergedOrderId is not null)
                {
                    return Redirect($"/Cart/Order/{order?.MergedOrderId}");
                }

                var cart = await GetCartByOrderIdAsync(order, mvcConfiguration.PostgresqlProd);

                if (AddPortingInfo is not null)
                {
                    var portRequest = await PortRequest.GetByOrderIdAsync(order.OrderId, mvcConfiguration.PostgresqlProd);

                    _ = cart.SetToSession(HttpContext.Session);

                    return View("Success", new OrderWithPorts
                    {
                        Order = order,
                        PortRequest = portRequest ?? new(),
                        PhoneNumbers = [.. cart.PortedPhoneNumbers]
                    });
                }
                else
                {
                    return View("Order", new CartResult { Cart = cart });
                }
            }
            else
            {
                return View("Order");
            }
        }

        public static async Task<Cart> GetCartByOrderIdAsync(Order order, string _postgresql)
        {
            var productOrders = await ProductOrder.GetAsync(order.OrderId, _postgresql);
            var purchasedPhoneNumbers = await PurchasedPhoneNumber.GetByOrderIdAsync(order.OrderId, _postgresql);
            var verifiedPhoneNumbers = await VerifiedPhoneNumber.GetByOrderIdAsync(order.OrderId, _postgresql);
            var portedPhoneNumbers = await PortedPhoneNumber.GetByOrderIdAsync(order.OrderId, _postgresql);

            // Rather than using a completely generic concept of a product we have two kind of products: phone number and everything else.
            // This is done for performance because we have 300k phone numbers where the DialedNumber is the primary key and perhaps 20 products where a guid is the key.
            int size = productOrders.Count();
            var products = new ConcurrentBag<Product>();
            var services = new ConcurrentBag<Service>();
            var coupons = new ConcurrentBag<Coupon>();

            await Parallel.ForEachAsync(productOrders, async (item, cls) =>
            {
                if (item.ProductId != Guid.Empty)
                {
                    var product = await Product.GetByIdAsync(item.ProductId, _postgresql);
                    if (product is not null)
                    {
                        products.Add(product);
                    }
                }
                else if (item.ServiceId != Guid.Empty)
                {
                    var service = await Service.GetAsync(item.ServiceId, _postgresql);
                    if (service is not null)
                    {
                        services.Add(service);
                    }
                }
                else if (item.CouponId is not null)
                {
                    var coupon = await Coupon.GetByIdAsync(item.CouponId ?? Guid.NewGuid(), _postgresql);
                    if (coupon is not null)
                    {
                        coupons.Add(coupon);
                    }
                }
            });

            var shipment = await ProductItem.GetByOrderIdAsync(order.OrderId, _postgresql);

            return new Cart
            {
                Order = order,
                PhoneNumbers = [],
                ProductOrders = [.. productOrders],
                Products = [.. products],
                Services = [.. services],
                Coupons = [.. coupons],
                PortedPhoneNumbers = [.. portedPhoneNumbers],
                VerifiedPhoneNumbers = [.. verifiedPhoneNumbers],
                PurchasedPhoneNumbers = [.. purchasedPhoneNumbers],
                Shipment = shipment?.FirstOrDefault() ?? new()
            };
        }

        [HttpGet]
        [Route("Cart/PortingInformation/{Id}")]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> PortingInformationForOrderByIdAsync(Guid Id)
        {
            if (Id != Guid.Empty)
            {
                var order = await Order.GetByIdAsync(Id, mvcConfiguration.PostgresqlProd);
                if (order is not null)
                {
                    var portRequest = await PortRequest.GetByOrderIdAsync(order.OrderId, mvcConfiguration.PostgresqlProd);
                    var portedPhoneNumbers = await PortedPhoneNumber.GetByOrderIdAsync(order.OrderId, mvcConfiguration.PostgresqlProd);

                    await Parallel.ForEachAsync(portedPhoneNumbers, async (phoneNumber, cls) =>
                    {
                        var numberName = await CnamBulkVs.GetAsync(phoneNumber.PortedDialedNumber.AsMemory(), mvcConfiguration.BulkVSAPIKEY.AsMemory());
                        phoneNumber.LrnLookup.LIDBName = string.IsNullOrWhiteSpace(numberName.name) ? string.Empty : numberName.name ?? string.Empty;
                    });

                    if (portedPhoneNumbers.Any())
                    {
                        return View("Success", new OrderWithPorts
                        {
                            Order = order,
                            PortRequest = portRequest ?? new(),
                            PhoneNumbers = [.. portedPhoneNumbers]
                        });
                    }
                }
                return Redirect($"/Cart/Order/{order?.OrderId}");
            }
            else
            {
                return Redirect($"/Cart/");
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> AddPortingInformationAsync(PortRequest portRequest)
        {
            var order = await Order.GetByIdAsync(portRequest.OrderId, mvcConfiguration.PostgresqlProd).ConfigureAwait(false);
            var portedNumbers = await PortedPhoneNumber.GetByOrderIdAsync(portRequest.OrderId, mvcConfiguration.PostgresqlProd);

            await Parallel.ForEachAsync(portedNumbers, async (phoneNumber, cls) =>
            {
                var numberName = await CnamBulkVs.GetAsync(phoneNumber.PortedDialedNumber.AsMemory(), mvcConfiguration.BulkVSAPIKEY.AsMemory());
                phoneNumber.LrnLookup.LIDBName = string.IsNullOrWhiteSpace(numberName.name) ? string.Empty : numberName.name ?? string.Empty;
            });

            portRequest.PortRequestId = Guid.NewGuid();

            // Prevent duplicate submissions of port requests.
            if (order is not null && order.OrderId != Guid.Empty)
            {
                var existing = await PortRequest.GetByOrderIdAsync(order.OrderId, mvcConfiguration.PostgresqlProd);

                if (existing is not null && existing.OrderId != Guid.Empty && existing.OrderId == order.OrderId)
                {
                    // Update the existing port request.
                    if (portRequest.BillImage != null && portRequest.BillImage.Length > 0)
                    {
                        try
                        {
                            using var stream = new System.IO.MemoryStream();
                            await portRequest.BillImage.CopyToAsync(stream);

                            var fileExtension = Path.GetExtension(portRequest.BillImage.FileName);
                            var fileName = $"{Guid.NewGuid()}{fileExtension}";

                            // Create a BlobServiceClient object which will be used to create a container client
                            BlobServiceClient blobServiceClient = new(mvcConfiguration.AzureStorageAccount);

                            //Create a unique name for the container
                            string containerName = existing.OrderId.ToString();

                            // Create the container and return a container client object
                            var containerClient = blobServiceClient.GetBlobContainerClient(containerName);
                            await containerClient.CreateIfNotExistsAsync();

                            // Get a reference to a blob
                            BlobClient blobClient = containerClient.GetBlobClient(fileName);

                            // Open the file and upload its data
                            // You have to rewind the MemoryStream before copying
                            stream.Seek(0, SeekOrigin.Begin);
                            await blobClient.UploadAsync(stream, true);

                            existing.BillImagePath = fileName;

                            Log.Information("[Port Request] BlobContainer: {Container} BlobClient: {Blob}", containerClient.Name, blobClient.Name);
                            Log.Information("[Port Request] Successfully saved the bill image to the server and attached it to the confirmation email.");
                        }
                        catch (Exception ex)
                        {
                            Log.Fatal("[Port Request] Failed to save the bill image to the server and attach it to the confirmation email.");
                            Log.Fatal("[Port Request] {Message}", ex.Message);
                            Log.Fatal("[Port Request] {InnerException}", ex.InnerException);
                            return View("Success", new OrderWithPorts
                            {
                                Order = order ?? new(),
                                PortRequest = portRequest,
                                PhoneNumbers = [.. portedNumbers],
                                AlertType = "alert-danger",
                                Message = $"😞 Failed to save the bill image file. {ex.Message} {ex.StackTrace}"
                            });
                        }
                    }

                    // Format the address information
                    Log.Information("[Port Request] Parsing address data from {Address}", portRequest.Address);
                    if (portRequest is not null && !string.IsNullOrWhiteSpace(portRequest.UnparsedAddress))
                    {
                        var addressParts = portRequest.UnparsedAddress.Split(", ");
                        if (addressParts.Length == 5)
                        {
                            portRequest.Address = addressParts[0];
                            portRequest.City = addressParts[1];
                            portRequest.State = addressParts[2];
                            portRequest.Zip = addressParts[3];
                            Log.Information("[Checkout] Address: {Address} City: {City} State: {State} Zip: {Zip}", portRequest.Address, portRequest.City, portRequest.State, portRequest.Zip);
                        }
                        else if (addressParts.Length == 6)
                        {
                            portRequest.Address = addressParts[0];
                            portRequest.Address2 = addressParts[1];
                            portRequest.City = addressParts[2];
                            portRequest.State = addressParts[3];
                            portRequest.Zip = addressParts[4];
                            Log.Information("[Checkout] Address: {Address} City: {City} State: {State} Zip: {Zip}", portRequest.Address, portRequest.City, portRequest.State, portRequest.Zip);
                        }
                        else
                        {
                            Log.Error("[Port Request] Failed automatic address formatting.");
                            return View("Success", new OrderWithPorts
                            {
                                Order = order ?? new(),
                                PortRequest = existing,
                                PhoneNumbers = [.. portedNumbers],
                                AlertType = "alert-warning",
                                Message = "😞 Failed to parse address. Please use the autocomplete and place the unit # in the Service Address 2 box."
                            });
                        }
                    }
                    else
                    {
                        Log.Error("[Port Request] No address information submitted.");
                        return View("Success", new OrderWithPorts
                        {
                            Order = order ?? new(),
                            PortRequest = existing,
                            PhoneNumbers = [.. portedNumbers],
                            AlertType = "alert-warning",
                            Message = "😞 Failed to parse address. Please make sure you've entered it correctly."
                        });
                    }

                    existing.BillingPhone = existing.BillingPhone != portRequest.BillingPhone ? portRequest.BillingPhone : existing.BillingPhone;
                    existing.BusinessContact = existing.BusinessContact != portRequest.BusinessContact ? portRequest.BusinessContact : existing.BusinessContact;
                    existing.ProviderAccountNumber = existing.ProviderAccountNumber != portRequest.ProviderAccountNumber ? portRequest.ProviderAccountNumber : existing.ProviderAccountNumber;
                    existing.BusinessName = existing.BusinessName != portRequest.BusinessName ? portRequest.BusinessName : existing.BusinessName;
                    existing.CallerId = existing.CallerId != portRequest.CallerId ? portRequest.CallerId : existing.CallerId;
                    existing.ProviderPIN = existing.ProviderPIN != portRequest.ProviderPIN ? portRequest.ProviderPIN : existing.ProviderPIN;
                    existing.PartialPort = existing.PartialPort != portRequest.PartialPort ? portRequest.PartialPort : existing.PartialPort;
                    existing.PartialPortDescription = existing.PartialPortDescription != portRequest.PartialPortDescription ? portRequest.PartialPortDescription : existing.PartialPortDescription;
                    existing.LocationType = existing.LocationType != portRequest.LocationType ? portRequest.LocationType : existing.LocationType;
                    existing.DateUpdated = DateTime.Now;

                    // Save the rest of the data to the DB.
                    var checkExisting = await existing.PutAsync(mvcConfiguration.PostgresqlProd);

                    if (checkExisting && order is not null)
                    {
                        // Associate the ported numbers with their porting information.
                        portRequest = await PortRequest.GetByOrderIdAsync(order.OrderId, mvcConfiguration.PostgresqlProd) ?? new();

                        await Parallel.ForEachAsync(portedNumbers, async (number, cls) =>
                        {
                            number.PortRequestId = portRequest.PortRequestId;
                            _ = await number.PutAsync(mvcConfiguration.PostgresqlProd);
                        });
                    }

                    // Reset the session and clear the Cart.
                    HttpContext.Session.Clear();

                    return View("Success", new OrderWithPorts
                    {
                        Order = order ?? new(),
                        PortRequest = existing,
                        Message = "✔️ Successfully updated your Porting information.",
                        AlertType = "alert-success",
                        PhoneNumbers = [.. portedNumbers],
                    });
                }
            }

            if (portRequest.BillImage != null && portRequest.BillImage.Length > 0)
            {
                try
                {
                    using var stream = new System.IO.MemoryStream();

                    await portRequest.BillImage.CopyToAsync(stream);

                    var fileExtension = Path.GetExtension(portRequest.BillImage.FileName);
                    var fileName = $"{Guid.NewGuid()}{fileExtension}";

                    // Create a BlobServiceClient object which will be used to create a container client
                    BlobServiceClient blobServiceClient = new(mvcConfiguration.AzureStorageAccount);

                    //Create a unique name for the container
                    string containerName = portRequest.OrderId.ToString();

                    // Create the container and return a container client object
                    var containerClient = blobServiceClient.GetBlobContainerClient(containerName);
                    await containerClient.CreateIfNotExistsAsync();

                    // Get a reference to a blob
                    BlobClient blobClient = containerClient.GetBlobClient(fileName);

                    // Open the file and upload its data
                    // You have to rewind the MemoryStream before copying
                    stream.Seek(0, SeekOrigin.Begin);
                    await blobClient.UploadAsync(stream, true);

                    portRequest.BillImagePath = fileName;

                    Log.Information("[Port Request] BlobContainer: {Container} BlobClient: {Blob}", containerClient.Name, blobClient.Name);
                    Log.Information("[Port Request] Successfully saved the bill image to the server and attached it to the confirmation email.");
                }
                catch (Exception ex)
                {
                    Log.Fatal("[Port Request] Failed to save the bill image to the server and attach it to the confirmation email.");
                    Log.Fatal("[Port Request] {Message}", ex.Message);
                    Log.Fatal("[Port Request] {InnerException}", ex.InnerException);
                    return View("Success", new OrderWithPorts
                    {
                        Order = order ?? new(),
                        PortRequest = portRequest,
                        PhoneNumbers = [.. portedNumbers],
                        AlertType = "alert-danger",
                        Message = $"😞 Failed to save the bill image file. {ex.Message} {ex.StackTrace}"
                    });
                }
            }

            // Format the address information
            Log.Information("[Port Request] Parsing address data from {UnparsedAddress}", portRequest.UnparsedAddress);
            if (portRequest is not null && !string.IsNullOrWhiteSpace(portRequest.UnparsedAddress))
            {
                var addressParts = portRequest.UnparsedAddress.Split(", ");
                if (addressParts.Length == 5)
                {
                    portRequest.Address = addressParts[0];
                    portRequest.City = addressParts[1];
                    portRequest.State = addressParts[2];
                    portRequest.Zip = addressParts[3];
                    Log.Information("[Checkout] Address: {Address} City: {City} State: {State} Zip: {Zip}", portRequest.Address, portRequest.City, portRequest.State, portRequest.Zip);
                }
                else if (addressParts.Length == 6)
                {
                    portRequest.Address = addressParts[0];
                    portRequest.Address2 = addressParts[1];
                    portRequest.City = addressParts[2];
                    portRequest.State = addressParts[3];
                    portRequest.Zip = addressParts[4];
                    Log.Information("[Checkout] Address: {Address} City: {City} State: {State} Zip: {Zip}", portRequest.Address, portRequest.City, portRequest.State, portRequest.Zip);
                }
                else
                {
                    Log.Error("[Port Request] Failed automatic address formatting.");
                    return View("Success", new OrderWithPorts
                    {
                        Order = order ?? new(),
                        PortRequest = portRequest,
                        PhoneNumbers = [.. portedNumbers],
                        AlertType = "alert-warning",
                        Message = "😞 Failed to parse address. Please use the autocomplete and place the unit # in the Service Address 2 box."
                    });
                }
            }
            else
            {
                Log.Error("[Port Request] No address information submitted.");
                return View("Success", new OrderWithPorts
                {
                    Order = order ?? new(),
                    PortRequest = portRequest ?? new(),
                    PhoneNumbers = [.. portedNumbers],
                    AlertType = "alert-warning",
                    Message = "😞 Failed to parse address. Please use the autocomplete and place the unit # in the Service Address 2 box."
                });
            }

            // Save the rest of the data to the DB.
            var checkPortRequest = await portRequest.PostAsync(mvcConfiguration.PostgresqlProd);

            if (checkPortRequest && order is not null)
            {
                // Associate the ported numbers with their porting information.
                portRequest = await PortRequest.GetByOrderIdAsync(order.OrderId, mvcConfiguration.PostgresqlProd) ?? new();

                ConcurrentBag<string> unformattedNumbers = [];
                await Parallel.ForEachAsync(portedNumbers, async (number, cls) =>
                {
                    number.PortRequestId = portRequest.PortRequestId;
                    var checkPortUpdate = await number.PutAsync(mvcConfiguration.PostgresqlProd);
                    unformattedNumbers.Add(number.PortedDialedNumber);
                });
                string formattedNumbers = string.Join("<br />", unformattedNumbers);

                // Send out the confirmation email.
                var confirmationEmail = new DataAccess.Models.Email
                {
                    PrimaryEmailAddress = order.Email,
                    CarbonCopy = mvcConfiguration.SmtpUsername,
                    MessageBody = $@"Hi {order.FirstName},
<br />
<br />
Thanks for adding porting information to your order!
<br />
<br />
Feel free to <a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>review the order here</a>, and let us know if you have any questions.
<br />
<br />
Numbers tied to this port request:
{formattedNumbers}
<br />
<br />
Sincerely,
<br />
Accelerate Networks
<br />
206-858-8757 (call or text)",
                    OrderId = order.OrderId,
                    Subject = $"Porting information added for {portedNumbers.FirstOrDefault()?.PortedDialedNumber}"
                };
                _ = await confirmationEmail.PostAsync(mvcConfiguration.PostgresqlProd);

                // Trigger the backwork process to run again and send this email.
                order.BackgroundWorkCompleted = false;
                _ = await order.PutAsync(mvcConfiguration.PostgresqlProd);

                // Reset the session and clear the Cart.
                HttpContext.Session.Clear();

                return View("Success", new OrderWithPorts
                {
                    Order = order,
                    PortRequest = portRequest,
                    PhoneNumbers = [.. portedNumbers],
                    Message = $"📨 A confirmation email will be sent to {order?.Email} shortly.",
                    AlertType = "alert-info",
                });
            }
            else
            {
                return RedirectToAction("Cart", "Order", portRequest.OrderId);
            }
        }

        [HttpPost("Cart/Submit")]
        [ValidateAntiForgeryToken]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> SubmitAsync(CartResult input)
        {
            var order = input.Cart.Order;

            if (order is not null && !string.IsNullOrWhiteSpace(order.Email))
            {
                await HttpContext.Session.LoadAsync();
                Cart cart = Cart.GetFromSession(HttpContext.Session);

                // The qualified fiber address is set by Cart/Add, never by the form, so carry it over from the session.
                order.InternetServiceAddress = cart.Order?.InternetServiceAddress ?? string.Empty;
                order.InternetBuildingKey = cart.Order?.InternetBuildingKey ?? string.Empty;
                cart.Order = order;

                // This is purely so that we can isolate the state of this call when it fails out.
                Log.Information("{@cart}", cart);

                try
                {
                    var emailValidation = await VerifyEmailByAddressAsync(order.Email.AsMemory());
                    if (emailValidation.MxRecordExists)
                    {
                        Log.Information("[Checkout] Email address {Email} has a valid domain: {Host}.", order.Email, emailValidation.EmailDomain.Host);
                    }
                    else
                    {
                        _ = cart.SetToSession(HttpContext.Session);
                        Log.Error("[Checkout] Email address {Email} has an invalid domain: {Host}.", order.Email, emailValidation.EmailDomain.Host);
                        var message = $"💀 The email server at {emailValidation.EmailDomain.Host} didn't have an MX record. Please supply a valid email address.";
                        return View("Order", new CartResult { Message = message, Cart = cart });
                    }
                }
                catch (Exception ex)
                {
                    _ = cart.SetToSession(HttpContext.Session);
                    Log.Error("[Checkout] Email address {Email} has an invalid domain. {Message}", order.Email, ex.Message);
                    var message = $"💀 The email server at {order.Email} didn't have an MX record. Please supply a valid email address.";
                    return View("Order", new CartResult { Message = message, Cart = cart });
                }

                // Validate the install date.
                if (order.InstallDate is not null && order.InstallDate < DateTime.Now.AddDays(1))
                {
                    order.InstallDate = null;
                    _ = cart.SetToSession(HttpContext.Session);
                    Log.Error("[Checkout] The install date needs to be at least one day in the future.");
                    var message = $"💀 The install date needs to be at least one day in the future.";
                    return View("Order", new CartResult { Message = message, Cart = cart });
                }

                if (order.FirstName == order.BusinessName || order.LastName == order.BusinessName)
                {
                    order.FirstName = string.Empty;
                    order.LastName = string.Empty;
                    _ = cart.SetToSession(HttpContext.Session);
                    Log.Error("[Checkout] Your business name cannot be the same as your last name or first name.");
                    var message = $"💀 Your business name cannot be the same as your last name or first name.";
                    return View("Order", new CartResult { Message = message, Cart = cart });
                }

                if (!string.IsNullOrWhiteSpace(order.AddressUnitNumber) && string.IsNullOrWhiteSpace(order.AddressUnitType))
                {
                    order.AddressUnitNumber = string.Empty;
                    order.AddressUnitType = string.Empty;
                    _ = cart.SetToSession(HttpContext.Session);
                    Log.Error("[Checkout] Please set the Unit Type for the Unit Number you provided.");
                    var message = $"💀 Please set the Unit Type for the Unit Number you provided.";
                    return View("Order", new CartResult { Message = message, Cart = cart });
                }

                if (order.Address == order.AddressUnitNumber)
                {
                    order.AddressUnitNumber = string.Empty;
                    _ = cart.SetToSession(HttpContext.Session);
                    Log.Error("[Checkout] The billing address and unit number cannot be the same.");
                    var message = $"💀 The billing address and unit number cannot be the same.";
                    return View("Order", new CartResult { Message = message, Cart = cart });
                }

                if (string.IsNullOrWhiteSpace(order.ContactPhoneNumber))
                {
                    _ = cart.SetToSession(HttpContext.Session);
                    Log.Error("[Checkout] The Direct phone number is missing.");
                    var message = $"💀 Please provide a direct contact phone number.";
                    return View("Order", new CartResult { Message = message, Cart = cart });
                }

                var checkParsed = PhoneNumbersNA.PhoneNumber.TryParse(order.ContactPhoneNumber, out var contact);

                if (checkParsed is false)
                {
                    order.ContactPhoneNumber = string.Empty;
                    _ = cart.SetToSession(HttpContext.Session);
                    Log.Error("[Checkout] The Direct phone number is not a dialable North American phone number.");
                    var message = $"💀 The Direct phone number is not a dialable North American phone number.";
                    return View("Order", new CartResult { Message = message, Cart = cart });
                }
                else
                {
                    try
                    {
                        var checkPortable = await ValidatePortability.GetAsync(contact.DialedNumber.AsMemory(), mvcConfiguration.BulkVSUsername.AsMemory(), mvcConfiguration.BulkVSPassword.AsMemory());
                        if (string.IsNullOrWhiteSpace(checkPortable.TN) || checkPortable.Portable is false)
                        {
                            order.ContactPhoneNumber = string.Empty;
                            _ = cart.SetToSession(HttpContext.Session);
                            Log.Error("[Checkout] The contact phone number is not a dialable North American phone number.");
                            var message = $"💀 The contact phone number is not a dialable North American phone number.";
                            return View("Order", new CartResult { Message = message, Cart = cart });
                        }
                    }
                    catch (Exception ex)
                    {
                        order.ContactPhoneNumber = string.Empty;
                        _ = cart.SetToSession(HttpContext.Session);
                        Log.Error("[Checkout] The contact phone number is not a dialable North American phone number. {Message}", ex.Message);
                        var message = $"💀 The contact phone number is not a dialable North American phone number.";
                        return View("Order", new CartResult { Message = message, Cart = cart });
                    }
                }

                if (cart.ProductOrders is null || cart.ProductOrders.Count == 0)
                {
                    // Give the user a better error message and tell them to try again
                    // Maybe save the cart to the database when the go to the cart page or when they hit the checkout button?
                    Log.Error("[Checkout] There are no product orders in this sessions cart. How did we get here???");
                    // Reset the session and clear the Cart.
                    HttpContext.Session.Clear();

                    return View("Order", new CartResult { Message = "💀 The server restarted and your Cart was lost. Please try it again now." });
                }

                var stdSeat = new Guid("16e2c639-445b-4ae6-9925-07300318206b");
                var concurrentSeat = new Guid("48eb4627-8692-4a3b-8be1-be64bbeea534");
                var hasVoiceProduct = (cart.PhoneNumbers?.Count > 0) || (cart.PurchasedPhoneNumbers?.Count > 0)
                    || (cart.PortedPhoneNumbers?.Count > 0) || (cart.VerifiedPhoneNumbers?.Count > 0)
                    || (cart.Products?.Count > 0)
                    || (cart.Services?.Any(x => x.ServiceId == stdSeat || x.ServiceId == concurrentSeat) ?? false);

                if (hasVoiceProduct && !order.VoiceProductAcknowledged)
                {
                    _ = cart.SetToSession(HttpContext.Session);
                    Log.Error("[Checkout] The NG911/E911 acknowledgment was not confirmed for an order containing a voice product.");
                    var message = "💀 Please acknowledge the 911 service notice before submitting your order.";
                    return View("Order", new CartResult { Message = message, Cart = cart });
                }

                if (hasVoiceProduct)
                {
                    order.VoiceProductAcknowledgedUtc = DateTime.Now;
                }

                if (InternetBundle.FiberConnections(cart.ProductOrders) > 0)
                {
                    if (string.IsNullOrWhiteSpace(order.InternetServiceAddress))
                    {
                        _ = cart.SetToSession(HttpContext.Session);
                        Log.Error("[Checkout] Fiber internet is in the cart without a qualified service address.");
                        var message = "💀 Please check your address on the Internet page before ordering fiber internet.";
                        return View("Order", new CartResult { Message = message, Cart = cart });
                    }

                    if (!InternetBundle.TermYears.Contains(order.InternetTermYears))
                    {
                        _ = cart.SetToSession(HttpContext.Session);
                        Log.Error("[Checkout] No contract term was selected for an order containing fiber internet.");
                        var message = "💀 Please select a 2, 3 or 5 year term for your fiber internet before submitting your order.";
                        return View("Order", new CartResult { Message = message, Cart = cart });
                    }
                }
                else
                {
                    order.InternetTermYears = 0;
                    order.InternetServiceAddress = string.Empty;
                    order.InternetBuildingKey = string.Empty;
                }

                order.DateSubmitted = DateTime.Now;

                if (order.OrderId != Guid.Empty)
                {
                    var orderExists = await Order.GetByIdAsync(order.OrderId, mvcConfiguration.PostgresqlProd);

                    // Create a new order.
                    if (orderExists is null)
                    {
                        // Prevent the background work from happening before it's queued up.
                        order.BackgroundWorkCompleted = true;

                        order = ParseAddress(ref order);

                        // Save to db.
                        var submittedOrder = await order.PostAsync(mvcConfiguration.PostgresqlProd);

                        // Send a confirmation email.
                        if (submittedOrder)
                        {
                            bool NoEmail = order.NoEmail;
                            order = await Order.GetByIdAsync(order.OrderId, mvcConfiguration.PostgresqlProd) ?? new();
                            order.NoEmail = NoEmail;

                            // Submit the number orders and track the total cost.
                            List<Line_Items> onetimeItems = [];
                            List<Line_Items> reoccuringItems = [];
                            List<PurchasedPhoneNumber> purchasedPhoneNumbers = [];
                            int totalCost = 0;
                            int totalNumberPurchasingCost = 0;
                            var totalPortingCost = 0;
                            string emailSubject = string.Empty;

                            // Create a single PIN for this order.
                            int pin = GetPortingPIN();

                            if (cart.Products is not null && cart.Products.Count > 0)
                            {
                                // Add the call out charge and install estimate to the Cart
                                Product onsite = await Product.GetByIdAsync(Guid.Parse("b174c76a-e067-4a6a-abcf-53b6d3a848e4"), mvcConfiguration.PostgresqlProd) ?? new();
                                Product estimate = await Product.GetByIdAsync(Guid.Parse("a032b3ba-da57-4ad3-90ec-c59a3505b075"), mvcConfiguration.PostgresqlProd) ?? new();

                                var installation = GetInstallTimes(ref cart, ref onsite, ref estimate);

                                if (order.OnsiteInstallation)
                                {
                                    // Add the install charges if they're not already in the Cart.
                                    var checkOnsiteExists = cart.Products.AsValueEnumerable().FirstOrDefault(x => x.ProductId == Guid.Parse("b174c76a-e067-4a6a-abcf-53b6d3a848e4"));
                                    var checkEstimateExists = cart.Products.AsValueEnumerable().FirstOrDefault(x => x.ProductId == Guid.Parse("a032b3ba-da57-4ad3-90ec-c59a3505b075"));

                                    if (checkOnsiteExists is null && checkEstimateExists is null)
                                    {
                                        ProductOrder onsiteProductOrder = installation.ProductOrderOnsite;
                                        ProductOrder estimateProductOrder = installation.ProductOrderEstimate;
                                        _ = cart.AddProduct(ref onsite, ref onsiteProductOrder);
                                        _ = cart.AddProduct(ref estimate, ref estimateProductOrder);
                                    }
                                }
                                else
                                {
                                    // Remove the install charges as this is now a remote install.
                                    var onsiteProduct = installation.ProductOrderOnsite;
                                    var estimateProduct = installation.ProductOrderEstimate;
                                    _ = cart.RemoveProduct(ref onsite, ref onsiteProduct);
                                    _ = cart.RemoveProduct(ref estimate, ref estimateProduct);
                                }
                            }

                            var summary = GetInvoiceItemsFromProductOrders(ref order, ref cart, ref onetimeItems, ref reoccuringItems, ref pin, ref purchasedPhoneNumbers);

                            emailSubject = summary.EmailSubject;
                            totalCost = summary.TotalCost;
                            totalNumberPurchasingCost = summary.TotalNumberPurchasingCost;
                            totalPortingCost = summary.TotalPortingCost;

                            // Save all the product orders to the DB.
                            await Parallel.ForEachAsync(cart.ProductOrders, async (productOrder, cls) =>
                            {
                                _ = await productOrder.PostAsync(mvcConfiguration.PostgresqlProd);
                            });

                            // Save the phone numbers so that the background task can pick them up.
                            await Parallel.ForEachAsync(purchasedPhoneNumbers, async (item, cls) =>
                            {
                                _ = await item.PostAsync(mvcConfiguration.PostgresqlProd);
                            });

                            // Handle hardware installation scenarios, if hardware is in the order.
                            if (cart?.Products is not null && cart.Products.Count != 0)
                            {
                                if (!order.OnsiteInstallation)
                                {
                                    onetimeItems.Add(new Line_Items
                                    {
                                        product_key = "Remote Installation",
                                        notes = $"We'll walk you through getting all your phones setup virtually.",
                                        cost = 0,
                                        quantity = 1
                                    });
                                }
                            }

                            if (cart is not null && cart.PortedPhoneNumbers is not null)
                            {
                                // Associate the ported numbers with this order.
                                await Parallel.ForEachAsync(cart.PortedPhoneNumbers, async (portedNumber, cls) =>
                                {
                                    portedNumber.OrderId = order.OrderId;
                                    _ = await portedNumber.PostAsync(mvcConfiguration.PostgresqlProd);
                                    Log.Information("[Checkout] Saved port request for number {PortedDialedNumber}.", portedNumber.PortedDialedNumber);
                                });
                            }

                            if (cart is not null && cart.VerifiedPhoneNumbers is not null)
                            {
                                // Associate the verified numbers with this order.
                                await Parallel.ForEachAsync(cart.VerifiedPhoneNumbers, async (verifiedNumber, cls) =>
                                {
                                    verifiedNumber.OrderId = order.OrderId;
                                    _ = await verifiedNumber.PostAsync(mvcConfiguration.PostgresqlProd);
                                    Log.Information("[Checkout] Saved Verified Number {VerifiedDialedNumber} to the Database.", verifiedNumber.VerifiedDialedNumber);

                                });
                            }

                            var billingTaxRate = await GetBillingTaxRateAsync(order, mvcConfiguration.InvoiceNinjaToken.AsMemory(), mvcConfiguration.PostgresqlProd);

                            // Create the confirmation email.
                            var confirmationEmail = new DataAccess.Models.Email
                            {
                                PrimaryEmailAddress = order.Email,
                                SalesEmailAddress = string.IsNullOrWhiteSpace(order.SalesEmail) ? string.Empty : order.SalesEmail,
                                CarbonCopy = mvcConfiguration.EmailOrders,
                                MessageBody = $@"Hi {order.FirstName},
<br />
<br />                                                                            
Thank you for choosing Accelerate Networks! 
<br />
<br />                                                                            
Your order has been submitted and <a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>can be reviewed here</a>, a delivery specialist will follow up with you soon.
<br />
<br />                                                                            
Thanks,
<br />                                                                            
Accelerate Networks
<br />                                                                            
206-858-8757 (call or text)",
                                OrderId = order.OrderId,
                                Subject = $"Order confirmation for {emailSubject}"
                            };

                            var billingClient = await GetBillingClientForOrderAsync(order, mvcConfiguration.InvoiceNinjaToken.AsMemory());

                            // If they want just a Quote, create a quote in the billing system, not an invoice.
                            if (order.Quote)
                            {
                                await CreateAndSendQuotesAsync(billingClient, onetimeItems, reoccuringItems, billingTaxRate, confirmationEmail, order, mvcConfiguration.InvoiceNinjaToken.AsMemory(), mvcConfiguration.PostgresqlProd.AsMemory());
                            }
                            else
                            {
                                await CreateAndSendInvoicesAsync(billingClient, onetimeItems, reoccuringItems, billingTaxRate, confirmationEmail, pin, cart ?? new(), order, mvcConfiguration.InvoiceNinjaToken.AsMemory(), mvcConfiguration.PostgresqlProd.AsMemory());
                            }

                            // Create a calendar invite for the install date.
                            if (order.InstallDate > DateTime.Now)
                            {
                                var end = order.InstallDate.GetValueOrDefault().AddHours(3);

                                var attendee = new Attendee
                                {
                                    CommonName = order.FirstName + " " + order.LastName,
                                    Rsvp = true,
                                    Value = new Uri($"mailto:{order.Email}")
                                };

                                var ourRep = string.IsNullOrWhiteSpace(order.SalesEmail) ? new Uri($"mailto:{mvcConfiguration.EmailOrders}") : new Uri($"mailto:{order.SalesEmail}");

                                var e = new CalendarEvent
                                {
                                    Start = new CalDateTime(order.InstallDate.GetValueOrDefault()),
                                    End = new CalDateTime(end),
                                    Summary = "Accelerate Networks Phone Install",
                                    Attendees = [attendee, new() { CommonName = "Accelerate Networks", Rsvp = true, Value = ourRep }],
                                    Organizer = new Organizer { CommonName = "Accelerate Networks", Value = new Uri($"mailto:{mvcConfiguration.EmailOrders}") },
                                };

                                var calendar = new Ical.Net.Calendar();
                                calendar.Events.Add(e);

                                var serializer = new CalendarSerializer();
                                var icalString = serializer.SerializeToString(calendar);

                                confirmationEmail.CalendarInvite = icalString ?? string.Empty;
                            }

                            // Suppress the confirmation emails.
                            if (order.NoEmail)
                            {
                                confirmationEmail.Completed = false;
                                confirmationEmail.PrimaryEmailAddress = string.IsNullOrWhiteSpace(order.SalesEmail) ? mvcConfiguration.EmailOrders : order.SalesEmail;
                                var checkSave = await confirmationEmail.PostAsync(mvcConfiguration.PostgresqlProd);
                                Log.Information("Suppressed sending out the confirmation emails for {OrderId}.", order.OrderId);
                            }
                            else
                            {
                                // Queue up the confirmation email.
                                confirmationEmail.Completed = false;
                                var checkSave = await confirmationEmail.PostAsync(mvcConfiguration.PostgresqlProd);
                                Log.Information("Sent out the confirmation emails for {OrderId}.", order.OrderId);
                            }

                            // Allow the background work to commence.
                            order.BackgroundWorkCompleted = false;
                            var checkOrderUpdate = order.PutAsync(mvcConfiguration.PostgresqlProd);

                            if (cart is not null && cart.PortedPhoneNumbers is not null && cart.PortedPhoneNumbers.Count != 0)
                            {
                                HttpContext.Session.Clear();

                                return View("Success", new OrderWithPorts
                                {
                                    Order = order,
                                    PhoneNumbers = [.. cart.PortedPhoneNumbers]
                                });
                            }
                            else
                            {
                                // Reset the session and clear the Cart. Show them their order?
                                HttpContext.Session.Clear();

                                return Redirect($"/Cart/Order/{cart?.Order?.OrderId}"); ;
                            }
                        }
                    }
                    // Display an existing order.
                    else
                    {
                        // Reset the session and clear the Cart.
                        HttpContext.Session.Clear();

                        return Redirect($"/Cart/Order/{cart?.Order?.OrderId}");
                    }
                }

                if (cart is not null && cart.Order is not null && cart.PortedPhoneNumbers is not null && cart.PortedPhoneNumbers.Count != 0)
                {
                    return View("Success", new OrderWithPorts
                    {
                        Order = cart.Order,
                        PhoneNumbers = [.. cart.PortedPhoneNumbers]
                    });
                }
                else
                {
                    return RedirectToAction("Cart", "Checkout");
                }
            }
            else
            {
                return RedirectToAction("Cart", "Checkout");
            }
        }

        public readonly record struct ProductOrderSummary(string EmailSubject, int TotalCost, int TotalPortingCost, int TotalNumberPurchasingCost);

        public static ProductOrderSummary GetInvoiceItemsFromProductOrders(ref Order order, ref Cart cart, ref List<Line_Items> onetimeItems, ref List<Line_Items> reoccuringItems, ref int PIN, ref List<PurchasedPhoneNumber> purchased)
        {
            string emailSubject = string.Empty;
            int totalCost = 0;
            int totalPortingCost = 0;
            int totalNumberPurchasingCost = 0;

            foreach (var nto in cart.PhoneNumbers)
            {
                var productOrder = cart.ProductOrders.AsValueEnumerable().Where(x => x.DialedNumber == nto.DialedNumber).FirstOrDefault();
                var numberToBePurchased = cart.PhoneNumbers.AsValueEnumerable().Where(x => x.DialedNumber == nto.DialedNumber).FirstOrDefault();

                if (productOrder is not null && numberToBePurchased is not null)
                {
                    productOrder.OrderId = order.OrderId;

                    var cost = nto.NumberType == "Executive" ? 200 : nto.NumberType == "Premium" ? 40 : nto.NumberType == "Standard" ? 20 : 20;

                    //var checkSubmitted = await productOrder.PostAsync(_postgresql);
                    var purchsedNumber = new PurchasedPhoneNumber
                    {
                        Completed = false,
                        DateIngested = numberToBePurchased.DateIngested,
                        DateOrdered = DateTime.Now,
                        NPA = numberToBePurchased.NPA,
                        NXX = numberToBePurchased.NXX,
                        XXXX = numberToBePurchased.XXXX,
                        DialedNumber = numberToBePurchased.DialedNumber,
                        IngestedFrom = numberToBePurchased.IngestedFrom,
                        NumberType = numberToBePurchased.NumberType,
                        OrderId = order.OrderId,
                        OrderResponse = string.Empty,
                        PIN = PIN.ToString()
                    };

                    //var checkPurchaseOrder = await purchsedNumber.PostAsync(_postgresql);

                    // Save these to the DB later.
                    purchased.Add(purchsedNumber);

                    totalNumberPurchasingCost += cost;

                    onetimeItems.Add(new Line_Items
                    {
                        product_key = nto.DialedNumber,
                        notes = $"{nto.NumberType} Phone Number",
                        cost = cost,
                        quantity = 1
                    });
                }
            }

            totalCost += totalNumberPurchasingCost;

            foreach (var productOrder in cart.ProductOrders)
            {
                productOrder.OrderId = order.OrderId;

                if (!string.IsNullOrWhiteSpace(productOrder.DialedNumber))
                {
                    emailSubject = string.IsNullOrWhiteSpace(emailSubject) ? productOrder.DialedNumber : emailSubject;
                }

                if (productOrder.PortedPhoneNumberId is not null)
                {
                    var ported = cart?.PortedPhoneNumbers?.Where(x => x.PortedPhoneNumberId == productOrder.PortedPhoneNumberId).FirstOrDefault();

                    var calculatedCost = 20;

                    if (ported is not null)
                    {
                        totalCost += calculatedCost;
                        onetimeItems.Add(new Line_Items
                        {
                            product_key = ported.PortedDialedNumber,
                            notes = $"Phone Number to Port to our Network",
                            cost = calculatedCost,
                            quantity = 1
                        });
                    }

                    totalPortingCost += calculatedCost;

                    emailSubject = string.IsNullOrWhiteSpace(emailSubject) ? productOrder.PortedDialedNumber : emailSubject;

                    //var checkSubmitted = await productOrder.PostAsync(_postgresql);
                }

                if (productOrder.VerifiedPhoneNumberId is not null)
                {
                    var verfied = cart?.VerifiedPhoneNumbers?.AsValueEnumerable().Where(x => x.VerifiedPhoneNumberId == productOrder.VerifiedPhoneNumberId).FirstOrDefault();

                    if (verfied is not null)
                    {
                        totalCost += 10;
                        onetimeItems.Add(new Line_Items
                        {
                            product_key = verfied.VerifiedDialedNumber,
                            notes = $"Phone Number to Verify Daily",
                            cost = 10,
                            quantity = 1
                        });
                    }

                    emailSubject = string.IsNullOrWhiteSpace(emailSubject) ? verfied?.VerifiedDialedNumber ?? string.Empty : emailSubject;

                    //var checkSubmitted = await productOrder.PostAsync(_postgresql);
                }

                if (productOrder.ProductId != Guid.Empty)
                {
                    var product = cart?.Products?.AsValueEnumerable().Where(x => x.ProductId == productOrder.ProductId).FirstOrDefault();

                    if (product is not null)
                    {
                        totalCost += product.Price;
                        onetimeItems.Add(new Line_Items
                        {
                            product_key = product.Name,
                            notes = $"{product.Description}",
                            cost = product.Price,
                            quantity = productOrder.Quantity
                        });
                    }

                    emailSubject = string.IsNullOrWhiteSpace(emailSubject) ? product?.Name ?? string.Empty : emailSubject;

                    //var checkSubmitted = await productOrder.PostAsync(_postgresql);
                }

                if (productOrder.ServiceId != Guid.Empty)
                {
                    var service = cart?.Services?.AsValueEnumerable().Where(x => x.ServiceId == productOrder.ServiceId).FirstOrDefault();

                    if (service is not null)
                    {
                        totalCost += service.Price;
                        reoccuringItems.Add(new Line_Items
                        {
                            product_key = service.Name,
                            notes = InternetBundle.IsFiberInternet(service.ServiceId) ? InternetBundle.FiberNotes(order.InternetTermYears, order.InternetServiceAddress, service.Description) : $"{service.Description}",
                            cost = service.Price,
                            quantity = productOrder.Quantity
                        });
                    }

                    emailSubject = string.IsNullOrWhiteSpace(emailSubject) ? service?.Name ?? string.Empty : emailSubject;

                    //var checkSubmitted = await productOrder.PostAsync(_postgresql);
                }

                // Apply coupon discounts
                if (productOrder.CouponId is not null)
                {
                    var coupon = cart?.Coupons?.AsValueEnumerable().Where(x => x.CouponId == productOrder.CouponId).FirstOrDefault();

                    if (coupon is not null)
                    {
                        if (coupon.Type == "Port")
                        {
                            totalCost -= totalPortingCost;
                            onetimeItems.Add(new Line_Items
                            {
                                product_key = coupon.Name,
                                notes = coupon.Description,
                                cost = totalPortingCost * -1,
                                quantity = 1
                            });
                        }
                        else if (coupon.Type == "Install")
                        {
                            // If they have selected onsite installation this coupon removes a $75 charge.
                            if (order.OnsiteInstallation)
                            {
                                onetimeItems.Add(new Line_Items
                                {
                                    product_key = coupon.Name,
                                    notes = coupon.Description,
                                    cost = 75 * -1,
                                    quantity = 1
                                });
                            }
                            else
                            {
                                onetimeItems.Add(new Line_Items
                                {
                                    product_key = coupon.Name,
                                    notes = coupon.Description,
                                    cost = 0,
                                    quantity = 1
                                });
                            }
                        }
                        else if (coupon.Type == "Number")
                        {
                            if (coupon.Name.Contains("20"))
                            {
                                var discountTo20 = cart?.PhoneNumbers is not null && cart.PhoneNumbers.Count != 0 ? cart.PhoneNumbers.Count * 20 :
                                cart?.PurchasedPhoneNumbers is not null && cart.PurchasedPhoneNumbers.Count != 0 ? cart.PurchasedPhoneNumbers.Count * 20 : 0;
                                totalCost -= totalNumberPurchasingCost - discountTo20;
                                onetimeItems.Add(new Line_Items
                                {
                                    product_key = coupon.Name,
                                    notes = coupon.Description,
                                    cost = (totalNumberPurchasingCost - discountTo20) * -1,
                                    quantity = 1
                                });
                            }
                            else
                            {
                                totalCost -= totalNumberPurchasingCost;
                                onetimeItems.Add(new Line_Items
                                {
                                    product_key = coupon.Name,
                                    notes = coupon.Description,
                                    cost = totalNumberPurchasingCost * -1,
                                    quantity = 1
                                });
                            }
                        }
                        else if (coupon.Type == "Service")
                        {
                            var servicesToDiscount = cart?.Services is not null && cart.Services.Count != 0 ? cart?.Services?.AsValueEnumerable().Where(x => x.Name.Contains("5G")).ToArray() : null;
                            if (servicesToDiscount is not null)
                            {
                                var partnerDiscount = 0;
                                foreach (var service in servicesToDiscount)
                                {
                                    var productOrderToDiscount = cart?.ProductOrders?.AsValueEnumerable().FirstOrDefault(x => x.ServiceId == service.ServiceId);
                                    if (productOrderToDiscount is not null)
                                    {
                                        partnerDiscount += productOrderToDiscount.Quantity * 10;
                                    }
                                }
                                totalCost -= partnerDiscount;
                                // With no 5G in the order the Partner coupon only qualifies fiber for the bundle discount, which has its own line.
                                if (partnerDiscount > 0)
                                {
                                    reoccuringItems.Add(new Line_Items
                                    {
                                        product_key = coupon.Name,
                                        notes = coupon.Description,
                                        cost = partnerDiscount * -1,
                                        quantity = 1
                                    });
                                }
                            }
                        }
                        else
                        {
                            onetimeItems.Add(new Line_Items
                            {
                                product_key = coupon.Name,
                                notes = coupon.Description,
                                cost = coupon.Value * -1,
                                quantity = 1
                            });
                        }
                    }

                    //var checkSubmitted = await productOrder.PostAsync(_postgresql);
                }
            }

            var bundleOrders = cart?.ProductOrders ?? [];
            if (InternetBundle.Discount(bundleOrders) > 0)
            {
                reoccuringItems.Add(new Line_Items
                {
                    product_key = InternetBundle.Name,
                    notes = InternetBundle.IsPartnerOnly(bundleOrders) ? InternetBundle.PartnerDescription : InternetBundle.Description,
                    cost = InternetBundle.DiscountPerConnection * -1,
                    quantity = InternetBundle.FiberConnections(bundleOrders)
                });
            }

            return new ProductOrderSummary(emailSubject ?? string.Empty, totalCost, totalPortingCost, totalNumberPurchasingCost);
        }

        public static int GetPortingPIN()
        {
            // Create a single PIN for this order.
            Random random = new();
            return random.Next(100000, 99999999);
        }

        public static async Task<TaxRateDatum> GetBillingTaxRateAsync(Order order, ReadOnlyMemory<char> _invoiceNinjaToken, string _postgresql = "")
        {
            // Customers marked tax exempt by email address are never taxed, wherever the order is.
            var exemption = await TaxExemptEmail.GetByEmailAsync(order.Email, _postgresql);
            if (exemption is not null)
            {
                var exemptRate = exemption.ToTaxRate();
                Log.Information("[Checkout] {Email} is tax exempt: {TaxName}.", order.Email, exemptRate.name);
                return exemptRate;
            }

            var billingTaxRate = new TaxRateDatum
            {
                name = "None",
                rate = 0M
            };

            // Handle the tax information for the invoice and fall back to simpler queries if we get failures.
            if (order.State is "WA" || order.State is "Washington")
            {
                try
                {
                    // Use our own API
                    var specificTaxRate = await DataAccess.TaxRate.GetSalesTaxAsync(order.Address.AsMemory(), string.Empty.AsMemory(), order.Zip.AsMemory());

                    // Validation rules to prevent impossible tax rates.
                    if (specificTaxRate.rate > 0 && specificTaxRate.rate < 0.15M && !string.IsNullOrWhiteSpace(specificTaxRate.name) && (order.State is "WA" || order.State is "Washington"))
                    {
                        var rateName = CultureInfo.CurrentCulture.TextInfo.ToTitleCase(specificTaxRate.name.ToLowerInvariant());
                        var quarter = specificTaxRate.effectiveDate.Month + 2 / 3;
                        var taxRateName = $"{rateName}, WA - {specificTaxRate.locationCode} - Q{quarter}{specificTaxRate.effectiveDate.Year}";
                        var taxRateValue = specificTaxRate.rate * 100M;

                        var existingTaxRates = await DataAccess.InvoiceNinja.TaxRate.GetAllAsync(_invoiceNinjaToken);
                        billingTaxRate = existingTaxRates.data.AsValueEnumerable().Where(x => x.name == taxRateName).FirstOrDefault();
                        if (string.IsNullOrWhiteSpace(billingTaxRate.name))
                        {
                            billingTaxRate = new TaxRateDatum
                            {
                                name = taxRateName,
                                rate = taxRateValue
                            };

                            var checkCreate = await billingTaxRate.PostAsync(_invoiceNinjaToken);
                        }

                        Log.Information($"[Checkout] {billingTaxRate.name} @ {billingTaxRate.rate}.");
                    }
                    else
                    {
                        Log.Fatal("[Checkout] Failed to get the Sale Tax rate from the local API for {Address}, {Zip}.", order.Address, order.Zip);
                    }

                }
                catch
                {
                    Log.Fatal("[Checkout] Failed to get the Sale Tax rate from the local API for {Address}, {Zip}.", order.Address, order.Zip);
                }

            }

            // Just in case things go wrong.
            if (billingTaxRate.rate > 15 || billingTaxRate.rate < 0)
            {
                billingTaxRate = billingTaxRate with { rate = 0 };
            }

            return billingTaxRate;
        }

        public static async Task<ClientDatum> GetBillingClientForOrderAsync(Order order, ReadOnlyMemory<char> _invoiceNinjaToken)
        {
            // Create a billing client and send out an invoice.
            var billingClients = await Client.GetByEmailAsync(order.Email, _invoiceNinjaToken.ToString());
            var billingClient = billingClients.data.AsValueEnumerable().FirstOrDefault();

            // To get the right data into invoice ninja 5 we must first create the billing client using a unique name,
            // and then update that billing client with the rest of the address and contact data once we have its id.
            if (string.IsNullOrWhiteSpace(billingClient.id))
            {
                // Create a new client in the billing system.
                var newBillingClient = new ClientDatum
                {
                    name = string.IsNullOrWhiteSpace(order.BusinessName) ? $"{order.FirstName} {order.LastName}" : order.BusinessName,
                    contacts = [
                        new() {
                                            email = order.Email,
                                            first_name = order.FirstName,
                                            last_name = order.LastName
                                        }
                    ],
                    address1 = order.Address,
                    address2 = order.Address2,
                    city = order.City,
                    state = order.State,
                    postal_code = order.Zip
                };

                // Create the client and get its id.
                var newClient = await newBillingClient.PostAsync(_invoiceNinjaToken);
                newBillingClient = newBillingClient with { id = newClient.id };
                //var billingClientContact = newBillingClient.contacts.AsValueEnumerable().FirstOrDefault();
                //var clientContact = newClient.contacts.AsValueEnumerable().FirstOrDefault();
                //if (!string.IsNullOrWhiteSpace(clientContact.id))
                //{
                //    billingClientContact = billingClientContact with { id = clientContact.id };
                //}
                billingClient = await newBillingClient.PutAsync(_invoiceNinjaToken);
                Log.Information("[Checkout] Created billing client {Name}, {Id}.", billingClient.name, billingClient.id);
                return billingClient;
            }
            else
            {
                Log.Information("[Checkout] Found billing client {Name}, {Id}.");
                return billingClient;
            }
        }

        public static async Task CreateAndSendQuotesAsync(ClientDatum billingClient, List<Line_Items> onetimeItems, List<Line_Items> reoccuringItems, TaxRateDatum billingTaxRate, Email confirmationEmail, Order order, ReadOnlyMemory<char> _invoiceNinjaToken, ReadOnlyMemory<char> _postgresql)
        {
            // Create the invoices for this order and submit it to the billing system.
            var upfrontInvoice = new InvoiceDatum
            {
                client_id = billingClient.id,
                line_items = [.. onetimeItems],
                tax_name1 = billingTaxRate.name,
                tax_rate1 = billingTaxRate.rate
            };

            // Mark the invoices as quotes.
            upfrontInvoice = upfrontInvoice with { entity_type = "quote" };
            var reoccurringInvoice = new InvoiceDatum
            {
                client_id = billingClient.id,
                line_items = [.. reoccuringItems],
                tax_name1 = billingTaxRate.name,
                tax_rate1 = billingTaxRate.rate,
                entity_type = "quote",
            };

            var hiddenReoccurringInvoice = new ReccurringInvoiceDatum
            {
                client_id = billingClient.id,
                line_items = [.. reoccuringItems],
                tax_name1 = billingTaxRate.name,
                tax_rate1 = billingTaxRate.rate,
                entity_type = "recurringInvoice",
                frequency_id = "5",
                auto_bill = "opt_out",
                auto_bill_enabled = false,
                next_send_date = DateTime.Now.AddMonths(1).ToString("yyyy-MM-dd HH:mm:ss"),
            };

            // Submit them to the billing system if they have items.
            if (upfrontInvoice.line_items.Length != 0 && reoccurringInvoice.line_items.Length != 0)
            {
                // Retry once on invoice creation failures.
                try
                {
                    var createNewOneTimeInvoice = await upfrontInvoice.PostAsync(_invoiceNinjaToken.ToString());
                    var createNewReoccurringInvoice = await reoccurringInvoice.PostAsync(_invoiceNinjaToken.ToString());
                    var createNewHiddenReoccurringInvoice = await hiddenReoccurringInvoice.PostAsync(_invoiceNinjaToken);

                    if (!string.IsNullOrWhiteSpace(createNewOneTimeInvoice.id) && !string.IsNullOrWhiteSpace(createNewReoccurringInvoice.id))
                    {
                        // Update the order with the billing system's client and the two invoice Id's.
                        order.BillingClientId = createNewOneTimeInvoice.client_id.ToString(CultureInfo.CurrentCulture);
                        order.BillingInvoiceId = createNewOneTimeInvoice.id.ToString(CultureInfo.CurrentCulture);
                        order.BillingInvoiceReoccuringId = createNewReoccurringInvoice.id.ToString(CultureInfo.CurrentCulture);
                        var checkQuoteUpdate = await order.PutAsync(_postgresql.ToString());

                        var oneTimeInvoiceLinks = await Invoice.GetByClientIdWithInoviceLinksAsync(createNewOneTimeInvoice.client_id, _invoiceNinjaToken.ToString(), true);
                        var oneTimeLink = oneTimeInvoiceLinks.AsValueEnumerable().Where(x => x.id == createNewOneTimeInvoice.id).FirstOrDefault().invitations.FirstOrDefault().link;
                        var reoccurringLink = oneTimeInvoiceLinks.AsValueEnumerable().Where(x => x.id == createNewReoccurringInvoice.id).FirstOrDefault().invitations.FirstOrDefault().link;

                        if (!string.IsNullOrWhiteSpace(reoccurringLink))
                        {
                            order.ReoccuringInvoiceLink = reoccurringLink;
                        }

                        if (!string.IsNullOrWhiteSpace(oneTimeLink))
                        {
                            order.UpfrontInvoiceLink = oneTimeLink;
                        }

                        confirmationEmail.Subject = $"Quote {createNewOneTimeInvoice.number} and {createNewReoccurringInvoice.number} - Accelerate Networks";
                        confirmationEmail.MessageBody = $@"Hi {order.FirstName},
<br />
<br />                                                                            
Thanks for considering Accelerate Networks, take a look at the <a href='{reoccurringLink}'>monthly service cost here</a>, and the <a href='{oneTimeLink}'>upfront cost here</a>.
<br />
<br />                                                                            
Your order has been submitted and <a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>can be reviewed here</a>, a delivery specialist will follow up with you soon.
<br />
<br />                                                                            
Let us know if you have any questions!
<br />
<br />                                                                            
Sincerely,
<br />                                                                            
Accelerate Networks
<br />                                                                            
206-858-8757 (call or text)";
                    }
                    else
                    {
                        Log.Fatal("[Checkout] Invoices were not successfully created in the billing system.");
                    }

                }
                catch (FlurlHttpException ex)
                {
                    var error = await ex.GetResponseStringAsync();
                    Log.Fatal("[Checkout] Failed to create the invoices in the billing system.");
                    Log.Fatal(error);
                    Log.Fatal("{@Upfront}", upfrontInvoice);
                    Log.Fatal("{@Reoccuring}", reoccurringInvoice);
                }
            }
            else if (reoccurringInvoice.line_items.Length != 0)
            {
                try
                {
                    // Submit them to the billing system.
                    var createNewReoccurringInvoice = await reoccurringInvoice.PostAsync(_invoiceNinjaToken.ToString());
                    var createNewHiddenReoccurringInvoice = await hiddenReoccurringInvoice.PostAsync(_invoiceNinjaToken);

                    if (!string.IsNullOrWhiteSpace(createNewReoccurringInvoice.id))
                    {
                        // Update the order with the billing system's client and the two invoice Id's.
                        order.BillingClientId = createNewReoccurringInvoice.client_id.ToString(CultureInfo.CurrentCulture);
                        order.BillingInvoiceReoccuringId = createNewReoccurringInvoice.id.ToString(CultureInfo.CurrentCulture);
                        var checkQuoteUpdate = await order.PutAsync(_postgresql.ToString());

                        var invoiceLinks = await Invoice.GetByClientIdWithInoviceLinksAsync(createNewReoccurringInvoice.client_id, _invoiceNinjaToken.ToString(), true);
                        var reoccurringLink = invoiceLinks.AsValueEnumerable().Where(x => x.id == createNewReoccurringInvoice.id).FirstOrDefault().invitations.FirstOrDefault().link;

                        if (!string.IsNullOrWhiteSpace(reoccurringLink))
                        {
                            order.ReoccuringInvoiceLink = reoccurringLink;
                        }

                        confirmationEmail.Subject = $"Quote {createNewReoccurringInvoice.number} - Accelerate Networks";
                        confirmationEmail.MessageBody = $@"Hi {order.FirstName},
<br />
<br />                                                                            
Thanks for considering Accelerate Networks, take a look at the <a href='{reoccurringLink}'>monthly service cost here</a>.
<br />
<br />                                                                            
Your order has been submitted and <a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>can be reviewed here</a>, a delivery specialist will follow up with you soon.
<br />
<br />
Let us know if you have any questions!
<br />
<br />                                                                            
Sincerely,
<br />                                                                            
Accelerate Networks
<br />                                                                            
206-858-8757 (call or text)";
                    }
                    else
                    {
                        Log.Fatal("[Checkout] Invoices were not successfully created in the billing system.");
                    }
                }
                catch (FlurlHttpException ex)
                {
                    var error = await ex.GetResponseStringAsync();
                    Log.Fatal(error);
                    Log.Fatal("[Checkout] Failed to create the invoices in the billing system on the first attempt.");
                    Log.Fatal("{@Reoccurring}", reoccurringInvoice);
                }
            }
            else if (upfrontInvoice.line_items.Length != 0)
            {
                try
                {
                    // Submit them to the billing system.
                    var createNewOneTimeInvoice = await upfrontInvoice.PostAsync(_invoiceNinjaToken.ToString());

                    if (!string.IsNullOrWhiteSpace(createNewOneTimeInvoice.id))
                    {
                        // Update the order with the billing system's client and the two invoice Id's.
                        order.BillingClientId = createNewOneTimeInvoice.client_id.ToString(CultureInfo.CurrentCulture);
                        order.BillingInvoiceId = createNewOneTimeInvoice.id.ToString(CultureInfo.CurrentCulture);
                        var checkQuoteUpdate = await order.PutAsync(_postgresql.ToString());

                        var invoiceLinks = await Invoice.GetByClientIdWithInoviceLinksAsync(createNewOneTimeInvoice.client_id, _invoiceNinjaToken.ToString(), true);
                        var oneTimeLink = invoiceLinks.AsValueEnumerable().Where(x => x.id == createNewOneTimeInvoice.id).FirstOrDefault().invitations.FirstOrDefault().link;

                        if (!string.IsNullOrWhiteSpace(oneTimeLink))
                        {
                            order.UpfrontInvoiceLink = oneTimeLink;
                        }

                        confirmationEmail.Subject = $"Quote {createNewOneTimeInvoice.number} - Accelerate Networks";
                        confirmationEmail.MessageBody = $@"Hi {order.FirstName},
<br />
<br />                                                                            
Thanks for considering Accelerate Networks, take a look at the <a href='{oneTimeLink}'>upfront cost here</a>.
<br />
<br />                                                                            
Your order has been submitted and <a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>can be reviewed here</a>, a delivery specialist will follow up with you soon.
<br />
<br />     
Let us know if you have any questions!
<br />
<br />                                                                            
Sincerely,
<br />                                                                            
Accelerate Networks
<br />                                                                            
206-858-8757 (call or text)";

                    }
                    else
                    {
                        Log.Fatal("[Checkout] Invoices were not successfully created in the billing system.");
                    }
                }
                catch (FlurlHttpException ex)
                {
                    var error = await ex.GetResponseStringAsync();
                    Log.Fatal(error);
                    Log.Fatal("[Checkout] Failed to create the invoices in the billing system on the first attempt.");
                    Log.Fatal("{@Upfront}", upfrontInvoice);
                }
            }
        }

        public static async Task CreateAndSendInvoicesAsync(ClientDatum billingClient, List<Line_Items> onetimeItems, List<Line_Items> reoccuringItems, TaxRateDatum billingTaxRate, DataAccess.Models.Email confirmationEmail, int pin, Cart cart, Order order, ReadOnlyMemory<char> _invoiceNinjaToken, ReadOnlyMemory<char> _postgresql)
        {
            // Create the invoices for this order and submit it to the billing system.
            var upfrontInvoice = new InvoiceDatum
            {
                client_id = billingClient.id,
                line_items = [.. onetimeItems],
                tax_name1 = billingTaxRate.name,
                tax_rate1 = billingTaxRate.rate
            };

            var reoccurringInvoice = new ReccurringInvoiceDatum()
            {
                client_id = billingClient.id,
                line_items = [.. reoccuringItems],
                tax_name1 = billingTaxRate.name,
                tax_rate1 = billingTaxRate.rate,
                entity_type = "recurringInvoice",
                frequency_id = "5",
                auto_bill = "opt_out",
                auto_bill_enabled = true,
                next_send_date = DateTime.Now.AddMonths(1).ToString("yyyy-MM-dd HH:mm:ss"),
                status_id = "2",
            };

            // Submit them to the billing system if they have items.
            if (upfrontInvoice.line_items.Length != 0 && reoccurringInvoice.line_items.Length != 0)
            {
                try
                {
                    var createNewOneTimeInvoice = await upfrontInvoice.PostAsync(_invoiceNinjaToken.ToString());
                    var createNewReoccurringInvoice = await reoccurringInvoice.PostAsync(_invoiceNinjaToken);

                    if (!string.IsNullOrWhiteSpace(createNewReoccurringInvoice.id))
                    {
                        // Update the order with the billing system's client and the two invoice Id's.
                        order.BillingClientId = createNewOneTimeInvoice.client_id.ToString(CultureInfo.CurrentCulture);
                        order.BillingInvoiceId = createNewOneTimeInvoice.id.ToString(CultureInfo.CurrentCulture);
                        order.BillingInvoiceReoccuringId = createNewReoccurringInvoice.id.ToString(CultureInfo.CurrentCulture);
                        var checkQuoteUpdate = await order.PutAsync(_postgresql.ToString());

                        var oneTimeInvoiceLinks = await Invoice.GetByClientIdWithInoviceLinksAsync(createNewOneTimeInvoice.client_id, _invoiceNinjaToken.ToString(), false);
                        var recurringInvoiceLinks = await ReccurringInvoice.GetByClientIdWithLinksAsync(createNewOneTimeInvoice.client_id, _invoiceNinjaToken.ToString());
                        var oneTimeLink = oneTimeInvoiceLinks.AsValueEnumerable().Where(x => x.id == createNewOneTimeInvoice.id).FirstOrDefault().invitations.FirstOrDefault().link;
                        var reoccurringLink = recurringInvoiceLinks.AsValueEnumerable().Where(x => x.id == createNewReoccurringInvoice.id).FirstOrDefault().invitations.FirstOrDefault().link;

                        if (!string.IsNullOrWhiteSpace(reoccurringLink))
                        {
                            order.ReoccuringInvoiceLink = reoccurringLink;
                        }

                        if (!string.IsNullOrWhiteSpace(oneTimeLink))
                        {
                            order.UpfrontInvoiceLink = oneTimeLink;
                        }

                        confirmationEmail.Subject = $"Order {createNewOneTimeInvoice.number} and {createNewReoccurringInvoice.number} - Accelerate Networks";
                        confirmationEmail.MessageBody = $@"Hi {order.FirstName},
<br />
<br />                                                                            
Thanks for choosing Accelerate Networks, take a look at the <a href='{reoccurringLink}'>monthly service cost here</a>, and the <a href='{oneTimeLink}'>upfront cost here</a>.
<br />
<br />                                                                            
Your order has been submitted and <a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>can be reviewed here</a>, a delivery specialist will follow up with you soon.
<br />
<br />                                                                            
Let us know if you have any questions!
<br />
<br />                                                                            
Sincerely,
<br />                                                                            
Accelerate Networks
<br />                                                                            
206-858-8757 (call or text)";
                    }
                    else
                    {
                        Log.Fatal("[Checkout] Invoices were not successfully created in the billing system.");
                    }
                }
                catch (FlurlHttpException ex)
                {
                    var error = await ex.GetResponseStringAsync();
                    Log.Fatal("[Checkout] Failed to create the invoices in the billing system on the first attempt.");
                    Log.Fatal(error);
                    Log.Fatal("{@Upfront}", upfrontInvoice);
                    Log.Fatal("{@Reoccurring}", reoccurringInvoice);
                }


            }
            else if (reoccurringInvoice.line_items.Length != 0)
            {
                // Bill upfront for the first month of reoccurring service so that we can get their payment information on file.
                upfrontInvoice = upfrontInvoice with { line_items = reoccurringInvoice.line_items };

                try
                {
                    var createNewReoccurringInvoice = await reoccurringInvoice.PostAsync(_invoiceNinjaToken);
                    var createNewOneTimeInvoice = await upfrontInvoice.PostAsync(_invoiceNinjaToken.ToString());
                    if (!string.IsNullOrWhiteSpace(createNewReoccurringInvoice.id) && !string.IsNullOrWhiteSpace(createNewOneTimeInvoice.id))
                    {
                        // Update the order with the billing system's client and the two invoice Id's.
                        order.BillingClientId = createNewReoccurringInvoice.client_id.ToString(CultureInfo.CurrentCulture);
                        order.BillingInvoiceId = createNewOneTimeInvoice.id.ToString(CultureInfo.CurrentCulture);
                        order.BillingInvoiceReoccuringId = createNewReoccurringInvoice.id.ToString(CultureInfo.CurrentCulture);
                        var checkQuoteUpdate = await order.PutAsync(_postgresql.ToString());

                        var oneTimeInvoiceLinks = await Invoice.GetByClientIdWithInoviceLinksAsync(createNewOneTimeInvoice.client_id, _invoiceNinjaToken.ToString(), false);
                        var recurringInvoiceLinks = await ReccurringInvoice.GetByClientIdWithLinksAsync(createNewOneTimeInvoice.client_id, _invoiceNinjaToken.ToString());
                        var oneTimeLink = oneTimeInvoiceLinks.AsValueEnumerable().Where(x => x.id == createNewOneTimeInvoice.id).FirstOrDefault().invitations.FirstOrDefault().link;
                        var reoccurringLink = recurringInvoiceLinks.AsValueEnumerable().Where(x => x.id == createNewReoccurringInvoice.id).FirstOrDefault().invitations.FirstOrDefault().link;

                        if (!string.IsNullOrWhiteSpace(reoccurringLink))
                        {
                            order.ReoccuringInvoiceLink = reoccurringLink;
                        }

                        if (!string.IsNullOrWhiteSpace(oneTimeLink))
                        {
                            order.UpfrontInvoiceLink = oneTimeLink;
                        }

                        confirmationEmail.Subject = $"Order {createNewOneTimeInvoice.number} and {createNewReoccurringInvoice.number} - Accelerate Networks";
                        confirmationEmail.MessageBody = $@"Hi {order.FirstName},
<br />
<br />                                                                            
Thanks for choosing Accelerate Networks, take a look at the <a href='{reoccurringLink}'>monthly service cost here</a>, and the <a href='{oneTimeLink}'>upfront cost here</a>.
<br />
<br />                                                                            
Your order has been submitted and <a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>can be reviewed here</a>, a delivery specialist will follow up with you soon.
<br />
<br />                                                                            
Let us know if you have any questions!
<br />
<br />                                                                            
Sincerely,
<br />                                                                            
Accelerate Networks
<br />                                                                            
206-858-8757 (call or text)";
                    }
                    else
                    {
                        Log.Fatal("[Checkout] Invoices were not successfully created in the billing system.");
                    }

                }
                catch (FlurlHttpException ex)
                {
                    var error = await ex.GetResponseStringAsync();
                    Log.Fatal("[Checkout] Failed to create the invoices in the billing system on the first attempt.");
                    Log.Fatal(error);
                    Log.Fatal("{@Reoccurring}", reoccurringInvoice);
                }
            }
            else if (upfrontInvoice.line_items.Length != 0)
            {
                try
                {
                    var createNewOneTimeInvoice = await upfrontInvoice.PostAsync(_invoiceNinjaToken.ToString());

                    if (!string.IsNullOrWhiteSpace(createNewOneTimeInvoice.id))
                    {
                        // Update the order with the billing system's client and the two invoice Id's.
                        order.BillingClientId = createNewOneTimeInvoice.client_id.ToString(CultureInfo.CurrentCulture);
                        order.BillingInvoiceId = createNewOneTimeInvoice.id.ToString(CultureInfo.CurrentCulture);
                        var checkQuoteUpdate = await order.PutAsync(_postgresql.ToString());

                        var invoiceLinks = await Invoice.GetByClientIdWithInoviceLinksAsync(createNewOneTimeInvoice.client_id, _invoiceNinjaToken.ToString(), false);
                        var oneTimeLink = invoiceLinks.AsValueEnumerable().Where(x => x.id == createNewOneTimeInvoice.id).FirstOrDefault().invitations.FirstOrDefault().link;

                        if (!string.IsNullOrWhiteSpace(oneTimeLink))
                        {
                            order.UpfrontInvoiceLink = oneTimeLink;
                        }

                        confirmationEmail.Subject = $"Order {createNewOneTimeInvoice.number} - Accelerate Networks";
                        confirmationEmail.MessageBody = $@"Hi {order.FirstName},
<br />
<br />                                                                            
Thanks for choosing Accelerate Networks, take a look at the <a href='{oneTimeLink}'>upfront cost here</a>.
<br />
<br />                                                                            
Your order has been submitted and <a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>can be reviewed here</a>, a delivery specialist will follow up with you soon.
<br />
<br />                                                                            
Let us know if you have any questions!
<br />
<br />                                                                            
Sincerely,
<br />                                                                            
Accelerate Networks
<br />                                                                            
206-858-8757 (call or text)";

                        // This order is just for purchasing phone numbers.
                        if (cart is not null && cart.PhoneNumbers is not null && cart.ProductOrders is not null && cart.PhoneNumbers.Count == cart.ProductOrders.Count)
                        {
                            var formattedNumbers = string.Empty;

                            foreach (var item in cart.PhoneNumbers)
                            {
                                formattedNumbers += item.IngestedFrom is "BulkVS" ? $"{item.DialedNumber} <strong>PIN: {pin}</strong><br />" : $"{item.DialedNumber}<br />";
                            }

                            if (cart.PhoneNumbers.Count > 1)
                            {
                                confirmationEmail.Subject = $"Order for {cart.PhoneNumbers.AsValueEnumerable().FirstOrDefault()?.DialedNumber} is complete!";
                                confirmationEmail.MessageBody = $@"Hi {order.FirstName},
<br />
<br />  
The order for {cart.PhoneNumbers.AsValueEnumerable().FirstOrDefault()?.DialedNumber} is ready, let us know if you would like this number to forward to another phone number immediately.
<br />
<br />  
To port these numbers to another provider, please pay <a href='{oneTimeLink}'>this invoice</a> and submit a port out request with your new provider using the following information:
<br />
<br />  
Account number: {cart.PhoneNumbers.AsValueEnumerable().FirstOrDefault()?.DialedNumber}
<br />  
Business Name: {order.BusinessName}
<br />  
Authorized Contact: {order.FirstName} {order.LastName}
<br />  
Address: {order.Address} {order.Address2} {order.City}, {order.State} {order.Zip}
<br />  
<br />  
{formattedNumbers}
<br />  
<a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>Original order</a>
<br />  
<br />  
If you need anything please let us know!
<br />  
<br /> 
Sincerely,
<br /> 
Accelerate Networks
<br /> 
206-858-8757 (call/text)";
                            }
                            else
                            {

                                confirmationEmail.Subject = $"Order for {cart.PhoneNumbers.AsValueEnumerable().FirstOrDefault()?.DialedNumber} is complete!";
                                confirmationEmail.MessageBody = $@"Hi {order.FirstName},
<br />
<br />  
The order for {cart.PhoneNumbers.AsValueEnumerable().FirstOrDefault()?.DialedNumber} is ready, let us know if you would like this number to forward to another phone number immediately.
<br />
<br />  
To port this number to another provider, please pay <a href='{oneTimeLink}'>this invoice</a> and submit a port out request with your new provider using the following information:
<br />
<br />  
Account number: {cart.PhoneNumbers.AsValueEnumerable().FirstOrDefault()?.DialedNumber}
<br />  
Business Name: {order.BusinessName}
<br />  
Authorized Contact: {order.FirstName} {order.LastName}
<br />  
Address: {order.Address} {order.Address2} {order.City}, {order.State} {order.Zip}
<br />  
PIN: {pin}
<br />  
<br />  
<a href='https://acceleratenetworks.com/Cart/Order/{order.OrderId}'>Original order</a>
<br />  
<br />  
If you need anything please let us know!
<br />  
<br /> 
Sincerely,
<br /> 
Accelerate Networks
<br /> 
206-858-8757 (call/text)";
                            }
                        }
                    }
                    else
                    {
                        Log.Fatal("[Checkout] Invoices were not successfully created in the billing system.");
                    }
                }
                catch (FlurlHttpException ex)
                {
                    var error = await ex.GetResponseStringAsync();
                    Log.Fatal("[Checkout] Failed to create the invoices in the billing system on the first attempt.");
                    Log.Fatal(error);
                    Log.Fatal("{@Upfront}", upfrontInvoice);
                }
            }
        }
        public readonly record struct ValidEmail(MailAddress EmailDomain, bool MxRecordExists);
        public static async Task<ValidEmail> VerifyEmailByAddressAsync(ReadOnlyMemory<char> email)
        {
            var emailDomain = new MailAddress(email.ToString());
            var lookup = new LookupClient();
            var result = await lookup.QueryAsync(emailDomain.Host, QueryType.MX);
            var record = result.Answers.MxRecords().AsValueEnumerable().FirstOrDefault();
            // RFC 7505 "null MX" (a lone record with Exchange ".") explicitly declares that the domain accepts no mail at all.
            var acceptsMail = record is not null && record.Exchange.Value != ".";
            return new ValidEmail(emailDomain, acceptsMail);
        }

        public static ref Order ParseAddress(ref Order order)
        {
            // Format the address information
            Log.Information("[Checkout] Parsing address data from {Address}", order.Address);
            var addressParts = order.UnparsedAddress.Split(", ");
            if (addressParts.Length == 5)
            {
                order.Address = addressParts[0];
                order.City = addressParts[1];
                order.State = addressParts[2];
                order.Zip = addressParts[3];
                Log.Information("[Checkout] Address: {Address} City: {City} State: {State} Zip: {Zip}", order.Address, order.City, order.State, order.Zip);
            }
            else if (addressParts.Length == 6)
            {
                order.Address = addressParts[0];
                //order.UnitTypeAndNumber = addressParts[1];
                order.City = addressParts[2];
                order.State = addressParts[3];
                order.Zip = addressParts[4];
                Log.Information("[Checkout] Address: {Address} City: {City} State: {State} Zip: {Zip}", order.Address, order.City, order.State, order.Zip);
            }
            else
            {
                Log.Error($"[Checkout] Failed automatic address formatting.");
            }

            // Fillout the address2 information from its components.
            if (!string.IsNullOrWhiteSpace(order.AddressUnitNumber))
            {
                order.Address2 = $"{order.AddressUnitType} {order.AddressUnitNumber}";
            }

            return ref order;
        }
    }
}