package dev.commshare.pathclient;

// A separate ordinary Android UID. Only the emulator lab's narrowly routed VPN
// may receive a test pattern. No system privileges, root, accounts or DNS.
import android.app.Activity;
import android.net.ConnectivityManager;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.RouteInfo;
import android.os.Build;
import android.os.Bundle;
import android.util.Log;
import android.widget.TextView;

import java.io.DataInputStream;
import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.util.Arrays;

public final class Client extends Activity implements Runnable {
    private TextView status;
    private final InetSocketAddress target = new InetSocketAddress("198.51.100.18", 8443);

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        status = new TextView(this);
        status.setTextSize(18);
        status.setPadding(40, 160, 40, 60);
        setContentView(status);
        report("Checking isolated VPN");
        if (!"ranchu".equals(Build.HARDWARE) && !"goldfish".equals(Build.HARDWARE)) {
            report("SKIP non-emulator");
            return;
        }
        new Thread(this, "path-check").start();
    }

    private void report(String text) {
        Log.i("CommSharePath", text);
        runOnUiThread(() -> status.setText("CommShare / PathClient\n\n" + text));
    }

    private boolean hasLabRoute() {
        ConnectivityManager cm = getSystemService(ConnectivityManager.class);
        Network n = cm.getActiveNetwork();
        if (n == null) return false;
        NetworkCapabilities caps = cm.getNetworkCapabilities(n);
        LinkProperties props = cm.getLinkProperties(n);
        if (caps == null || !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) || props == null) return false;
        boolean ownsAddress = false, exactRoute = false;
        for (LinkAddress a : props.getLinkAddresses()) {
            if ("192.0.2.2".equals(a.getAddress().getHostAddress()) && a.getPrefixLength() == 32)
                ownsAddress = true;
        }
        for (RouteInfo r : props.getRoutes()) {
            if (r.isDefaultRoute()) return false;
            if (target.getAddress().equals(r.getDestination().getAddress()) && r.getDestination().getPrefixLength() == 32)
                exactRoute = true;
        }
        return ownsAddress && exactRoute;
    }

    @Override public void run() {
        String stage = "VPN";
        try {
            for (int n = 0; n < 12 && !hasLabRoute(); n++) Thread.sleep(250);
            if (!hasLabRoute()) { report("SKIP no matching VPN route"); return; }
            byte[] sent = new byte[8192];
            byte[] reply = new byte[sent.length];
            for (int k = 0; k < sent.length; k++) sent[k] = (byte)(17 + 29 * k);
            stage = "TCP";
            try (Socket stream = new Socket()) {
                stream.setSoTimeout(12000);
                stream.connect(target, 12000);
                stream.getOutputStream().write(sent);
                new DataInputStream(stream.getInputStream()).readFully(reply);
                if (!Arrays.equals(reply, sent)) throw new IOException();
            }
            report("TCP 8192 OK");
            stage = "UDP";
            if (!hasLabRoute()) throw new IOException();
            try (DatagramSocket socket = new DatagramSocket()) {
                socket.connect(target);
                socket.setSoTimeout(6000);
                for (int n : new int[]{32, 1180, 41}) {
                    Arrays.fill(reply, (byte)0);
                    socket.send(new DatagramPacket(sent, n, target));
                    DatagramPacket packet = new DatagramPacket(reply, reply.length);
                    socket.receive(packet);
                    if (packet.getLength() != n || !target.equals(packet.getSocketAddress())) throw new IOException();
                    for (int j = 0; j < n; j++) if (sent[j] != reply[j]) throw new IOException();
                }
            }
            report("PASS isolated TCP 8192 and UDP 32/1180/41");
        } catch (Exception e) {
            report("FAIL " + stage + " / " + e.getClass().getSimpleName());
        }
    }
}
