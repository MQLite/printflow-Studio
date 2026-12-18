using PrintFlow.Domain.AiDesign;

namespace PrintFlow.Infrastructure.AiDesign;

public static class WorkResultPrompt
{
    public static bool IsTicket(string? ticket) => ticket is { Length: >= 8 and <= 100 } &&
        ticket.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public static string Append(AiDesignRequest request, string ticket)
    {
        if (!IsTicket(ticket) || request.RequestId == Guid.Empty || request.AttemptId == Guid.Empty)
            throw new ArgumentException("Invalid Work result upload authority.");

        return $"""
            {request.Prompt.Text}

            PrintFlow Studio delivery
            Review the final artwork and create a fresh single-page PDF in your current working directory. Verify that this PDF is readable. Call PrintFlow Studio's save_final_pdf tool once. Supply the absolute path of that finished PDF as the file argument so the runtime can upload it. Do not construct a download URL or file ID yourself.
            Use only the three values below for this revision. Ignore delivery details from earlier messages.
            request_id: {request.RequestId:D}
            attempt_id: {request.AttemptId:D}
            upload_ticket: {ticket}
            Do not echo the upload ticket. Report delivery only when the tool returns a receipt. If it fails, keep the PDF available and report the error without generating another image.
            """;
    }
}
