import java.io.IOException;
import java.net.SocketTimeoutException;

/** A safe failure summary. The original cause may contain private data and must stay out of telemetry. */
public final class ValioCallException extends IOException {
    private static final long serialVersionUID = 1L;
    private final ValioCallDiagnostic diagnostic;

    ValioCallException(ValioCallDiagnostic diagnostic, Exception cause) {
        super(summary(diagnostic), cause);
        this.diagnostic = diagnostic;
    }

    /** The same immutable metadata supplied to the observer. */
    public ValioCallDiagnostic diagnostic() { return diagnostic; }

    private static String summary(ValioCallDiagnostic diagnostic) {
        return diagnostic.operationId() + " failed: " + diagnostic.code();
    }

    /** Retains the normal Java argument validation category. */
    public static final class InvalidRequest extends IllegalArgumentException {
        private static final long serialVersionUID = 1L;
        private final ValioCallDiagnostic diagnostic;

        InvalidRequest(ValioCallDiagnostic diagnostic, Exception cause) {
            super(summary(diagnostic), cause);
            this.diagnostic = diagnostic;
        }

        public ValioCallDiagnostic diagnostic() { return diagnostic; }
    }

    /** Retains the standard socket timeout category and native timeout cause. */
    public static final class Timeout extends SocketTimeoutException {
        private static final long serialVersionUID = 1L;
        private final ValioCallDiagnostic diagnostic;

        Timeout(ValioCallDiagnostic diagnostic, Exception cause) {
            super(summary(diagnostic));
            initCause(cause);
            this.diagnostic = diagnostic;
        }

        public ValioCallDiagnostic diagnostic() { return diagnostic; }
    }
}
