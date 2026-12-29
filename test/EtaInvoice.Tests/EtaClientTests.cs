using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EtaInvoice.Models;
using EtaInvoice.Signing;
using EtaInvoice.Validation;
using NUnit.Framework;

namespace EtaInvoice.Tests
{
    [TestFixture]
    public class EtaClientTests
    {
        private const string TokenJson = @"{ ""access_token"": ""test-token"", ""token_type"": ""Bearer"", ""expires_in"": 3600 }";

        private static EtaClientOptions Options() => new EtaClientOptions
        {
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret"
        };

        private static EtaDocument ValidDocument() => new EtaDocument
        {
            Issuer = new Taxpayer
            {
                Type = TaxpayerTypes.Business,
                Id = "123456789",
                Name = "Test Company",
                Address = new TaxpayerAddress
                {
                    BranchId = "0",
                    Country = "EG",
                    Governate = "Cairo",
                    RegionCity = "Nasr City",
                    Street = "Main St",
                    BuildingNumber = "10"
                }
            },
            Receiver = new Taxpayer
            {
                Type = TaxpayerTypes.Business,
                Id = "987654321",
                Name = "Buyer Co",
                Address = new TaxpayerAddress
                {
                    Country = "EG",
                    Governate = "Giza",
                    RegionCity = "Dokki",
                    Street = "Side St",
                    BuildingNumber = "5"
                }
            },
            DocumentType = DocumentTypes.Invoice,
            DocumentTypeVersion = "1.0",
            DateTimeIssued = DateTime.UtcNow.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            TaxpayerActivityCode = "1234",
            InternalId = "INV-001",
            InvoiceLines = new List<InvoiceLine>
            {
                new InvoiceLine
                {
                    Description = "Consulting service",
                    ItemType = "EGS",
                    ItemCode = "EG-1234",
                    UnitType = "EA",
                    Quantity = 1,
                    UnitValue = new UnitValue { CurrencySold = "EGP", AmountEGP = 1000m },
                    SalesTotal = 1000m,
                    Total = 1140m,
                    TaxableItems = new List<TaxableItem>
                    {
                        new TaxableItem { TaxType = "T1", SubType = "V009", Amount = 140m, Rate = 14m }
                    }
                }
            },
            TotalSalesAmount = 1000m,
            NetAmount = 1000m,
            TaxTotals = new List<TaxTotal> { new TaxTotal { TaxType = "T1", Amount = 140m } },
            TotalAmount = 1140m
        };

        private class SequencedHandler : HttpMessageHandler
        {
            private readonly Queue<(string Body, HttpStatusCode Status)> _responses;
            public List<(string Method, string Url, string Body, string AuthHeader)> Requests { get; }
                = new List<(string, string, string, string)>();

            public SequencedHandler(IEnumerable<string> bodies, HttpStatusCode status = HttpStatusCode.OK)
                : this(bodies.Select(b => (b, status)))
            {
            }

            public SequencedHandler(IEnumerable<(string Body, HttpStatusCode Status)> responses)
            {
                _responses = new Queue<(string, HttpStatusCode)>(responses);
            }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content == null ? null : await request.Content.ReadAsStringAsync();
                string auth = null;
                if (request.Headers.Authorization != null)
                    auth = request.Headers.Authorization.Scheme + " " + request.Headers.Authorization.Parameter;
                Requests.Add((request.Method.Method, request.RequestUri.ToString(), body, auth));
                var (responseBody, status) = _responses.Dequeue();
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
                };
            }
        }

        private class StubSigner : IDocumentSigner
        {
            public string SeenCanonicalJson { get; private set; }
            public Task<string> SignAsync(string canonicalDocumentJson, CancellationToken cancellationToken = default)
            {
                SeenCanonicalJson = canonicalDocumentJson;
                return Task.FromResult("stub-signature-base64");
            }
        }

        [Test]
        public void MissingCredentials_Throw()
        {
            Assert.Throws<ArgumentException>((Action)(() => new EtaClient(new EtaClientOptions())));
        }

        [Test]
        public async Task AccessToken_IsCached()
        {
            var handler = new SequencedHandler(new[] { TokenJson });
            var client = new EtaClient(Options(), new HttpClient(handler));

            var first = await client.GetAccessTokenAsync();
            var second = await client.GetAccessTokenAsync();

            Assert.That(first, Is.EqualTo("test-token"));
            Assert.That(second, Is.EqualTo(first));
            Assert.That(handler.Requests.Count, Is.EqualTo(1)); // token endpoint hit only once
            Assert.That(handler.Requests[0].Url.EndsWith("/connect/token"), Is.True);
            Assert.That(handler.Requests[0].Body, Does.Contain("grant_type=client_credentials"));
            Assert.That(handler.Requests[0].Body, Does.Contain("scope=InvoicingAPI"));
            Assert.That(handler.Requests[0].AuthHeader, Does.StartWith("Basic "));
        }

        [Test]
        public async Task SubmitDocuments_PostsCorrectShape_AndAttachesSignature()
        {
            var handler = new SequencedHandler(new[]
            {
                TokenJson,
                @"{ ""submissionUUID"": ""SUB123"",
                     ""acceptedDocuments"": [ { ""uuid"": ""DOC1"", ""longId"": ""LONG1"", ""internalId"": ""INV-001"" } ],
                     ""rejectedDocuments"": [] }"
            }, HttpStatusCode.Accepted);
            var client = new EtaClient(Options(), new HttpClient(handler));
            var signer = new StubSigner();

            var result = await client.SubmitDocumentsAsync(new[] { ValidDocument() }, signer);

            Assert.That(result.SubmissionUuid, Is.EqualTo("SUB123"));
            Assert.That(result.AcceptedDocuments.Count, Is.EqualTo(1));
            Assert.That(result.AcceptedDocuments[0].Uuid, Is.EqualTo("DOC1"));
            Assert.That(result.RejectedDocuments.Count, Is.EqualTo(0));

            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            var submit = handler.Requests[1];
            Assert.That(submit.Method, Is.EqualTo("POST"));
            Assert.That(submit.Url, Does.Contain("/api/v1.0/documentsubmissions/"));
            Assert.That(submit.AuthHeader, Is.EqualTo("Bearer test-token"));

            using (var doc = JsonDocument.Parse(submit.Body))
            {
                var documents = doc.RootElement.GetProperty("documents");
                Assert.That(documents.GetArrayLength(), Is.EqualTo(1));
                var first = documents[0];
                Assert.That(first.GetProperty("documentType").GetString(), Is.EqualTo("i"));
                var signatures = first.GetProperty("signatures");
                Assert.That(signatures.GetArrayLength(), Is.EqualTo(1));
                Assert.That(signatures[0].GetProperty("type").GetString(), Is.EqualTo("I"));
                Assert.That(signatures[0].GetProperty("value").GetString(), Is.EqualTo("stub-signature-base64"));
            }

            // The signer received canonical JSON without the signatures section.
            Assert.That(signer.SeenCanonicalJson, Is.Not.Null);
            Assert.That(signer.SeenCanonicalJson, Does.Not.Contain("signatures"));
            Assert.That(signer.SeenCanonicalJson, Does.Contain(@"""documentType"":""i"""));
        }

        [Test]
        public async Task SubmitDocuments_ParsesRejectedDocuments()
        {
            var handler = new SequencedHandler(new[]
            {
                TokenJson,
                @"{ ""submissionUUID"": ""SUB123"",
                     ""acceptedDocuments"": [],
                     ""rejectedDocuments"": [ { ""internalId"": ""INV-002"",
                        ""error"": { ""code"": ""BadStructure"", ""message"": ""Invalid line"", ""target"": ""invoiceLines"" } } ] }"
            }, HttpStatusCode.Accepted);
            var client = new EtaClient(Options(), new HttpClient(handler));

            var result = await client.SubmitDocumentsAsync(new[] { ValidDocument() });

            Assert.That(result.RejectedDocuments.Count, Is.EqualTo(1));
            Assert.That(result.RejectedDocuments[0].InternalId, Is.EqualTo("INV-002"));
            Assert.That(result.RejectedDocuments[0].Error.Code, Is.EqualTo("BadStructure"));
        }

        [Test]
        public async Task GetDocumentDetails_ParsesValidationResults()
        {
            var handler = new SequencedHandler(new[]
            {
                TokenJson,
                @"{ ""submissionUUID"": ""SUB123"", ""status"": ""valid"",
                     ""validationResults"": { ""status"": ""Valid"",
                       ""validationSteps"": [ { ""name"": ""GS1 code validator"", ""status"": ""Valid"" } ] },
                     ""document"": { ""documentType"": ""i"" } }"
            });
            var client = new EtaClient(Options(), new HttpClient(handler));

            var details = await client.GetDocumentDetailsAsync("DOC1");

            Assert.That(details.Status, Is.EqualTo("valid"));
            Assert.That(details.ValidationResults.Status, Is.EqualTo("Valid"));
            Assert.That(details.ValidationResults.ValidationSteps.Count, Is.EqualTo(1));
            Assert.That(details.Document.GetProperty("documentType").GetString(), Is.EqualTo("i"));
            Assert.That(handler.Requests[1].Url, Does.Contain("/api/v1.0/documents/DOC1/details"));
        }

        [Test]
        public async Task GetSubmission_ParsesSummary()
        {
            var handler = new SequencedHandler(new[]
            {
                TokenJson,
                @"{ ""uuid"": ""SUB123"", ""documentCount"": 1, ""overallStatus"": ""valid"",
                     ""documentSummary"": [ { ""uuid"": ""DOC1"", ""internalId"": ""INV-001"",
                        ""typeName"": ""i"", ""status"": ""valid"", ""total"": 1140 } ],
                     ""documentSummaryMetadata"": { ""totalPages"": 1, ""totalCount"": 1 } }"
            });
            var client = new EtaClient(Options(), new HttpClient(handler));

            var info = await client.GetSubmissionAsync("SUB123");

            Assert.That(info.OverallStatus, Is.EqualTo("valid"));
            Assert.That(info.DocumentSummary.Count, Is.EqualTo(1));
            Assert.That(info.DocumentSummary[0].Uuid, Is.EqualTo("DOC1"));
            Assert.That(handler.Requests[1].Url, Does.Contain("pageNo=1"));
        }

        [Test]
        public async Task CancelDocument_SendsPutWithCancelledStatus()
        {
            var handler = new SequencedHandler(new[] { TokenJson, @"{}" });
            var client = new EtaClient(Options(), new HttpClient(handler));

            await client.CancelDocumentAsync("DOC1", "Wrong buyer details");

            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            var req = handler.Requests[1];
            Assert.That(req.Method, Is.EqualTo("PUT"));
            Assert.That(req.Url, Does.Contain("/api/v1.0/documents/state/DOC1/state"));
            using (var doc = JsonDocument.Parse(req.Body))
            {
                Assert.That(doc.RootElement.GetProperty("status").GetString(), Is.EqualTo("cancelled"));
                Assert.That(doc.RootElement.GetProperty("reason").GetString(), Is.EqualTo("Wrong buyer details"));
            }
        }

        [Test]
        public async Task RejectDocument_SendsPutWithRejectedStatus()
        {
            var handler = new SequencedHandler(new[] { TokenJson, @"{}" });
            var client = new EtaClient(Options(), new HttpClient(handler));

            await client.RejectDocumentAsync("DOC1", "Received incorrect invoice");

            var req = handler.Requests[1];
            Assert.That(req.Method, Is.EqualTo("PUT"));
            using (var doc = JsonDocument.Parse(req.Body))
                Assert.That(doc.RootElement.GetProperty("status").GetString(), Is.EqualTo("rejected"));
        }

        [Test]
        public async Task SearchDocuments_BuildsQueryString()
        {
            var handler = new SequencedHandler(new[]
            {
                TokenJson,
                @"{ ""result"": [], ""metadata"": { ""continuationToken"": ""EndofResultSet"" } }"
            });
            var client = new EtaClient(Options(), new HttpClient(handler));

            var result = await client.SearchDocumentsAsync(new SearchDocumentsQuery
            {
                SubmissionDateFrom = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
                SubmissionDateTo = new DateTime(2026, 10, 8, 0, 0, 0, DateTimeKind.Utc),
                DocumentType = DocumentTypes.Invoice,
                Status = "Valid"
            });

            Assert.That(result.Metadata.ContinuationToken, Is.EqualTo("EndofResultSet"));
            var url = handler.Requests[1].Url;
            Assert.That(url, Does.Contain("/api/v1.0/documents/search?"));
            Assert.That(url, Does.Contain("submissionDateFrom=2026-10-01T00%3A00%3A00"));
            Assert.That(url, Does.Contain("documentType=i"));
        }

        [Test]
        public async Task DeclineCancellation_SendsPutToDeclineCancelation()
        {
            var handler = new SequencedHandler(new[] { TokenJson, @"{}" });
            var client = new EtaClient(Options(), new HttpClient(handler));

            await client.DeclineCancellationAsync("DOC1");

            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            var req = handler.Requests[1];
            Assert.That(req.Method, Is.EqualTo("PUT"));
            Assert.That(req.Url, Does.Contain("/api/v1.0/documents/state/DOC1/decline/cancelation"));
            Assert.That(req.Body, Is.Null); // no request body
        }

        [Test]
        public async Task DeclineRejection_SendsPutToDeclineRejection()
        {
            var handler = new SequencedHandler(new[] { TokenJson, @"{}" });
            var client = new EtaClient(Options(), new HttpClient(handler));

            await client.DeclineRejectionAsync("DOC1");

            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            var req = handler.Requests[1];
            Assert.That(req.Method, Is.EqualTo("PUT"));
            Assert.That(req.Url, Does.Contain("/api/v1.0/documents/state/DOC1/decline/rejection"));
            Assert.That(req.Body, Is.Null); // no request body
        }

        [Test]
        public async Task GetRecentDocuments_BuildsQueryString_AndParsesResult()
        {
            var handler = new SequencedHandler(new[]
            {
                TokenJson,
                @"{ ""result"": [ { ""uuid"": ""DOC1"", ""internalId"": ""INV-001"",
                      ""typeName"": ""i"", ""status"": ""Valid"", ""total"": 1140 } ],
                     ""metadata"": { ""totalPages"": 3, ""totalCount"": 55,
                       ""queryContainsCompleteResultSet"": false, ""remainingRecordsCount"": 10 } }"
            });
            var client = new EtaClient(Options(), new HttpClient(handler));

            var result = await client.GetRecentDocumentsAsync(new RecentDocumentsQuery
            {
                PageNo = 1,
                PageSize = 20,
                Direction = "Sent",
                Status = "Valid"
            });

            Assert.That(result.Result.Count, Is.EqualTo(1));
            Assert.That(result.Result[0].Uuid, Is.EqualTo("DOC1"));
            Assert.That(result.Metadata.TotalPages, Is.EqualTo(3));
            Assert.That(result.Metadata.TotalCount, Is.EqualTo(55));
            Assert.That(result.Metadata.QueryContainsCompleteResultSet, Is.EqualTo(false));
            Assert.That(result.Metadata.RemainingRecordsCount, Is.EqualTo(10));

            var url = handler.Requests[1].Url;
            Assert.That(url, Does.Contain("/api/v1.0/documents/recent?"));
            Assert.That(url, Does.Contain("pageNo=1"));
            Assert.That(url, Does.Contain("pageSize=20"));
            Assert.That(url, Does.Contain("direction=Sent"));
        }

        [Test]
        public void ApiError_ThrowsTypedException_WithErrorCode()
        {
            var handler = new SequencedHandler(
                new[]
                {
                    (TokenJson, HttpStatusCode.OK),
                    (@"{ ""code"": ""DuplicateSubmission"", ""message"": ""Already submitted"" }",
                        HttpStatusCode.UnprocessableEntity)
                });
            var client = new EtaClient(Options(), new HttpClient(handler));

            var ex = Assert.ThrowsAsync<EtaApiException>((Func<Task>)(() =>
                client.SubmitDocumentsAsync(new[] { ValidDocument() })));

            Assert.That(ex.StatusCode, Is.EqualTo(422));
            Assert.That(ex.ErrorCode, Is.EqualTo("DuplicateSubmission"));
        }

        [Test]
        public void Validator_AcceptsValidDocument()
        {
            var errors = EtaDocumentValidator.Validate(ValidDocument());
            Assert.That(errors, Is.Empty);
        }

        [Test]
        public void Validator_RejectsBrokenDocument()
        {
            var doc = ValidDocument();
            doc.Issuer = null;
            doc.InvoiceLines.Clear();
            doc.TotalAmount = 0;

            var errors = EtaDocumentValidator.Validate(doc);

            Assert.That(errors, Is.Not.Empty);
            Assert.That(string.Join(";", errors), Does.Contain("issuer is required"));
        }

        [Test]
        public void CanonicalJson_IsDeterministic_AndSorted()
        {
            var first = EtaCanonicalJson.ToCanonicalJson(ValidDocument());
            var second = EtaCanonicalJson.ToCanonicalJson(ValidDocument());

            Assert.That(second, Is.EqualTo(first));
            // No whitespace between JSON tokens (values may still contain spaces).
            Assert.That(first, Does.Not.Contain("\": "));
            Assert.That(first, Does.Not.Contain("\", "));
            // issuer comes before receiver alphabetically
            Assert.That(first.IndexOf("\"issuer\"", StringComparison.Ordinal),
                        Is.LessThan(first.IndexOf("\"receiver\"", StringComparison.Ordinal)));
        }
    }
}
