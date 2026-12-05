package pjfc.worker;

import android.content.ComponentName;
import android.content.Context;
import android.content.ServiceConnection;
import android.content.pm.PackageManager;
import android.os.Binder;
import android.os.IBinder;
import android.os.Parcel;
import android.os.RemoteException;
import android.util.Log;
import androidx.annotation.Keep;
import rikka.shizuku.Shizuku;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;
import java.util.regex.Pattern;

@Keep
public final class WorkerLauncher {
    private static final String DESCRIPTOR = "pjfc.worker.LaunchService";
    private static final String TAG = "pjfc-worker";
    private static final int START = IBinder.FIRST_CALL_TRANSACTION;
    private static final int DESTROY = 16777115;
    private static final int SHELL_UID = 2000;
    private static final AtomicInteger permissionRequests = new AtomicInteger();

    private WorkerLauncher() {}

    public static String tryStart(Context context, String launchRoot, String runtimeHash, boolean allowNonShell) {
        try {
            if (!awaitBinder()) return "Shizuku is unavailable.";
            int version = Shizuku.getVersion();
            if (version < 13) return "Shizuku server API " + version + " is too old. Version 13 or newer is required.";
            int uid = Shizuku.getUid();
            if (uid < 0) return "Shizuku did not report its UID.";
            if (uid != SHELL_UID && !allowNonShell)
                return "Shizuku is running as UID " + uid + ". Allow non-shell Android workers in Security settings or start Shizuku in ADB mode (UID 2000).";
            if (!requestPermission()) return "Shizuku did not grant launch permission.";

            Shizuku.UserServiceArgs args = new Shizuku.UserServiceArgs(
                    new ComponentName(context.getPackageName(), LaunchService.class.getName()))
                    .processNameSuffix("pjfc_worker_launcher").daemon(false);
            CountDownLatch connected = new CountDownLatch(1);
            AtomicReference<IBinder> remote = new AtomicReference<>();
            ServiceConnection connection = new ServiceConnection() {
                @Override public void onServiceConnected(ComponentName name, IBinder binder) {
                    remote.set(binder);
                    connected.countDown();
                }

                @Override public void onServiceDisconnected(ComponentName name) {
                    connected.countDown();
                }
            };

            try {
                Shizuku.bindUserService(args, connection);
                if (!connected.await(8, TimeUnit.SECONDS) || remote.get() == null)
                    return "Shizuku could not bind the worker launcher.";

                Parcel data = Parcel.obtain();
                Parcel reply = Parcel.obtain();
                try {
                    data.writeInterfaceToken(DESCRIPTOR);
                    data.writeString(launchRoot);
                    data.writeString(runtimeHash);
                    data.writeBoolean(allowNonShell);
                    if (!remote.get().transact(START, data, reply, 0))
                        return "Shizuku rejected the worker launch.";
                    reply.readException();
                    return reply.readString();
                } finally {
                    data.recycle();
                    reply.recycle();
                }
            } finally {
                try {
                    Shizuku.unbindUserService(args, connection, true);
                } catch (RuntimeException e) {
                    Log.w(TAG, "Cannot release Shizuku worker launcher", e);
                }
            }
        } catch (Exception e) {
            Log.w(TAG, "Shizuku worker launch failed", e);
            return "Shizuku could not start the worker service.";
        }
    }

    private static boolean awaitBinder() throws InterruptedException {
        if (Shizuku.pingBinder()) return true;
        CountDownLatch received = new CountDownLatch(1);
        Shizuku.OnBinderReceivedListener listener = received::countDown;
        Shizuku.addBinderReceivedListenerSticky(listener);
        try {
            return received.await(2, TimeUnit.SECONDS) && Shizuku.pingBinder();
        } finally {
            Shizuku.removeBinderReceivedListener(listener);
        }
    }

    private static boolean requestPermission() throws InterruptedException {
        if (Shizuku.checkSelfPermission() == PackageManager.PERMISSION_GRANTED) return true;
        if (Shizuku.shouldShowRequestPermissionRationale()) return false;
        int request = permissionRequests.incrementAndGet();
        CountDownLatch answered = new CountDownLatch(1);
        Shizuku.OnRequestPermissionResultListener listener = (code, result) -> {
            if (code == request) answered.countDown();
        };
        Shizuku.addRequestPermissionResultListener(listener);
        try {
            Shizuku.requestPermission(request);
            return answered.await(30, TimeUnit.SECONDS) && Shizuku.checkSelfPermission() == PackageManager.PERMISSION_GRANTED;
        } finally {
            Shizuku.removeRequestPermissionResultListener(listener);
        }
    }

    @Keep
    public static final class LaunchService extends Binder {
        private final Context context;

        @Keep
        public LaunchService(Context context) {
            this.context = context;
        }

        @Override
        protected boolean onTransact(int code, Parcel data, Parcel reply, int flags) throws RemoteException {
            if (code == DESTROY && Binder.getCallingUid() == android.os.Process.myUid()) {
                System.exit(0);
                return true;
            }
            if (code != START) return super.onTransact(code, data, reply, flags);
            data.enforceInterface(DESCRIPTOR);
            if (Binder.getCallingUid() != context.getApplicationInfo().uid)
                throw new SecurityException("Invalid Android worker launcher caller.");

            String launch = data.readString();
            String hash = data.readString();
            boolean allowNonShell = data.dataAvail() > 0 && data.readBoolean();
            if (android.os.Process.myUid() != SHELL_UID && !allowNonShell)
                throw new SecurityException("Non-shell Android worker launches are disabled.");
            String allowed = "/storage/[^/]+(?:/[0-9]+)?/Android/data/" + Pattern.quote(context.getPackageName())
                    + "/files/PluginWorkers/launches/[0-9a-f]{32}";
            if (launch == null || !launch.matches(allowed) || hash == null || !hash.matches("[0-9a-f]{64}"))
                throw new IllegalArgumentException("Invalid Android worker launch path.");

            String error = null;
            try {
                String nativeDirectory = context.getApplicationInfo().nativeLibraryDir;
                Process starter = new ProcessBuilder("/system/bin/sh", "-c",
                        "set -o pipefail; /system/bin/unzip -p \"$1\" assets/pjfc-workers/start.sh | /system/bin/sh -s -- \"$2\" \"$3\" \"$4\" /data/local/tmp \"$5\"",
                        "pjfc-worker", context.getApplicationInfo().sourceDir, launch, hash, allowNonShell ? "1" : "0",
                        nativeDirectory == null ? "" : nativeDirectory)
                        .redirectErrorStream(true).redirectInput(new File("/dev/null")).start();
                try (InputStream output = starter.getInputStream()) {
                    if (!starter.waitFor(5, TimeUnit.SECONDS)) {
                        starter.destroy();
                        error = "The Android worker bootstrap did not finish starting.";
                    } else if (starter.exitValue() != 0) {
                        byte[] message = new byte[1024];
                        int length = output.read(message);
                        error = length > 0 ? new String(message, 0, length, StandardCharsets.UTF_8).trim()
                                : "The Android worker bootstrap failed.";
                    }
                }
            } catch (IOException | InterruptedException e) {
                Log.w(TAG, "Cannot run the Android worker bootstrap", e);
                error = "Cannot run the Android worker bootstrap.";
            }
            reply.writeNoException();
            reply.writeString(error);
            return true;
        }
    }
}
